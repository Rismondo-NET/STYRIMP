"use client"

import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import SettingsNav from "@/components/SettingsNav"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { buildLinks } from "@/lib/navigation"
import { signInPath, read, post, type SignInCustomer, type SignInSettings } from "@/lib/access-requests"
import styles from "@/components/GeneralSettings.module.css"

export function useSettings(request: typeof fetch) {
  return useQuery({ queryKey: ["customer-sign-in"], retry: false, refetchOnWindowFocus: false,
    queryFn: ({ signal }) => read<SignInSettings>(request, "", signal) })
}

export function MissingApp() {
  return <p className="notice-banner notice-banner-warning">The customer app is missing. Ask the server administrator to configure it. Existing decisions and guest sign-in settings stay unchanged.</p>
}

export function ReadProblem({ error, retry }: { error: Error; retry: () => void }) {
  return <div role="alert" className="notice-banner notice-banner-error">{error.message === "denied"
    ? "Only partner administrators can review customer sign-in. Sign in with an administrator account."
    : <>Could not load customer access. Check your connection. <Button variant="outline" onClick={retry}>Try again</Button></>}</div>
}

export default function CustomerSignIn({ request = fetch, preview = false }: { request?: typeof fetch; preview?: boolean }) {
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
  const { data, error, refetch } = useSettings(request)
  const [selected, select] = useState<SignInCustomer>()
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState("")
  async function save(customer: SignInCustomer) {
    if (busy) return
    setBusy(true)
    setNotice("")
    try {
      const response = await post(request, signInPath + "/" + customer.id, {
        expectedEnabled: customer.enabled, enabled: !customer.enabled, expectedApproved: customer.approved,
      })
      if (response.status === 403) setNotice("Access denied. Sign in as a partner administrator.")
      else if (response.status === 409) setNotice("The setting, approvals or availability changed. Check the latest details before trying again.")
      else if (response.ok) setNotice(`Customer sign-in turned ${customer.enabled ? "off" : "on"} for ${customer.name}.`)
      else throw new Error()
    } catch {
      setNotice("Could not confirm the change. Check the latest setting before trying again.")
    } finally {
      await refetch()
      select(undefined)
      setBusy(false)
    }
  }
  const affected = selected && selected.status === "active" && !selected.paused && data?.configured ? selected.approved : 0
  return <div className={styles.page}>
    <header className="portal-page-title"><h1 className="page-heading">Customer sign-in</h1></header>
    <SettingsNav active="customerSignIn" preview={preview} />
    <p>Customers can use their own Microsoft Entra accounts to request portal access. A partner administrator must approve each person and assign one role.</p>
    {notice && <p className="notice-banner notice-banner-info" role="status">{notice}</p>}
    {error ? <ReadProblem error={error} retry={refetch} /> : !data ? <p role="status">Checking customer sign-in…</p> : <>
      {!data.configured && <MissingApp />}
      {data.customers.some(c => c.paused) && <p className="notice-banner notice-banner-warning">Customer access is paused after a restore. <a className="summary-link" href={links.recovery}>Open access recovery</a></p>}
      <section className={styles.panel}>
        <h2>{data.configured ? "Customer app configured" : "Customer app unavailable"}</h2>
        <p className={styles.note}>Turning sign-in off keeps all decisions. It never restores guest access automatically.</p>
        <div className={styles.section}><a className="summary-link" href={links.accessRequests}>Review access requests ({data.pending} pending)</a></div>
      </section>
      <section className={styles.panel}>
        <h2>Sign-in by customer</h2>
        {!data.customers.length && <p className={styles.note}>Add a customer before enabling sign-in.</p>}
        {data.customers.map(c => <label className={styles.toggle} key={c.id}>
          <span>{c.name}<small>{c.status === "active" ? "Active" : "Suspended"}{c.paused && " · Paused after restore"} · {c.enabled ? "On" : "Off"} · {c.pending} pending · {c.approved} approved</small></span>
          <input type="checkbox" className="customers-switch" role="switch" aria-label={`Customer sign-in for ${c.name}`}
            disabled={!c.enabled && (!data.configured || c.status !== "active" || c.paused)}
            checked={c.enabled} onChange={() => select(c)} />
        </label>)}
      </section>
    </>}
    {selected && <Modal title={`Turn ${selected.enabled ? "off" : "on"} sign-in for ${selected.name}?`}
      description={selected.enabled ? `${affected} ${affected === 1 ? "person loses" : "people lose"} customer access. New requests stop.`
        : `${selected.approved} approved accounts can use the portal. New users must request access.`}
      onClose={() => select(undefined)} isBusy={busy} footer={<>
        <Button variant="outline" disabled={busy} onClick={() => select(undefined)}>Cancel</Button>
        <Button variant={selected.enabled ? "destructive" : "default"} disabled={busy} onClick={() => save(selected)}>
          {busy ? "Saving setting…" : selected.enabled ? "Turn off sign-in" : "Turn on sign-in"}
        </Button>
      </>}>
      <p>All decisions stay in place. Guest access is never restored automatically.</p>
    </Modal>}
  </div>
}
