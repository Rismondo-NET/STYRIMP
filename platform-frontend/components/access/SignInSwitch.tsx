"use client"

import { useEffect, useRef, useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { confirmationChanged, signInPath, read, post, type SignInCustomer, type SignInSettings } from "@/lib/access-requests"

export function useSettings(request: typeof fetch) {
  return useQuery({ queryKey: ["customer-sign-in"], retry: false, refetchOnWindowFocus: false,
    queryFn: ({ signal }) => read<SignInSettings>(request, "", signal) })
}

export function ReadProblem({ error, retry }: { error: Error; retry: () => void }) {
  return <div role="alert" className="notice-banner notice-banner-error">{error.message === "denied"
    ? "Only partner administrators can review customer sign-in. Sign in with an administrator account."
    : <>Could not load customer access. Check your connection. <Button variant="outline" onClick={retry}>Try again</Button></>}</div>
}

export function useSignInChanges(request: typeof fetch) {
  const query = useSettings(request)
  const { data, refetch } = query
  const [confirmation, select] = useState<{ customer: SignInCustomer; clientId?: string | null }>()
  const selected = confirmation?.customer
  const [guests, setGuests] = useState<boolean>()
  const [busy, setBusy] = useState(false)
  const saving = useRef(false)
  const [notice, setNotice] = useState<{ text: string; failed?: boolean }>()
  const noticeRef = useRef<HTMLParagraphElement>(null)
  if (!busy && confirmation && (query.error || data && confirmationChanged(confirmation.customer, confirmation.clientId, data))) {
    select(undefined)
    setNotice({ text: "The setting changed. Check it again.", failed: true })
  }
  // A switch that can no longer be used cannot take the focus back from the dialog.
  useEffect(() => {
    if (notice && !busy && document.activeElement === document.body) noticeRef.current?.focus()
  }, [notice, busy])
  function save(customer: SignInCustomer) {
    return change("/" + customer.id, { expectedEnabled: customer.enabled, enabled: !customer.enabled, expectedApproved: customer.approved },
      `Customer sign-in turned ${customer.enabled ? "off" : "on"} for ${customer.name}.`)
  }
  async function change(path: string, body: object, done: string) {
    if (saving.current) return
    saving.current = true
    setBusy(true)
    setNotice(undefined)
    const fail = (text: string) => setNotice({ text, failed: true })
    try {
      const response = await post(request, signInPath + path, body)
      if (response.status === 403) fail("Access denied. Sign in as a partner administrator.")
      else if (response.status === 409) {
        const reason = path === "/new-guests" ? await response.json().catch(() => null) : null
        fail(reason?.message ?? "The setting, approvals or availability changed. Check the latest details before trying again.")
      }
      else if (response.ok) setNotice({ text: done })
      else throw new Error()
    } catch {
      fail("Could not confirm the change. Check the latest setting before trying again.")
    } finally {
      await refetch()
      select(undefined)
      setGuests(undefined)
      saving.current = false
      setBusy(false)
    }
  }
  const affected = selected && selected.status === "active" && !selected.paused && data?.configured ? selected.approved : 0
  const feedback = <>
    {notice && <p ref={noticeRef} tabIndex={-1} className={`notice-banner notice-banner-${notice.failed ? "error" : "info"}`}
      role={notice.failed ? "alert" : "status"}>{notice.text}</p>}
    {selected && !query.error && <Modal title={`Turn ${selected.enabled ? "off" : "on"} sign-in for ${selected.name}?`}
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
  </>
  return { ...query, busy, change, guests, setGuests, setNotice, feedback,
    toggle: (c: SignInCustomer, configured: boolean) => <input type="checkbox" className="customers-switch" role="switch" aria-label={`Customer sign-in for ${c.name}`}
      disabled={busy || (!c.enabled && (!configured || c.status !== "active" || c.paused))}
      checked={c.enabled} onChange={() => select({ customer: c, clientId: data?.clientId })} /> }
}
