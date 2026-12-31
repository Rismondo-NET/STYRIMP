"use client"

import { useEffect, useRef, useState, type ReactNode } from "react"
import { useQuery } from "@tanstack/react-query"
import { Drawer } from "./inventory/InventoryTable"
import { Button } from "./ui/button"
import { exportPath } from "./licenses/subscription-status"
import { formatDateTime } from "@/lib/datetime"
import { licenseSyncFailed, orderModes, visibleModules } from "@/lib/customers"
import { externalSteps, openWork, requestExport, syncAge, termEnd, type EndServiceReport, type Step } from "@/lib/end-service"
import type { buildConsoleLinks } from "@/lib/navigation"
import type { CustomerSummary } from "@/types/customers"
import styles from "./EndService.module.css"

type Props = {
  customer: CustomerSummary
  links: ReturnType<typeof buildConsoleLinks>
  jobsEnabled?: boolean
  request: typeof fetch
  close: () => void
  changeStatus: () => void
}

const unknown = "Unknown · Could not check"
const onOff = (enabled?: boolean) => enabled == null ? unknown : enabled ? "On" : "Off"
const linked = (value?: boolean | null) => value == null ? unknown : value ? "Linked" : "Not linked"
const connections = (value?: EndServiceReport["credentials"]) => value ? `${value.dedicated} for this customer · ${value.shared} shared` : unknown

export function SuspensionEffects() {
  return <>
    <p>Running device moves stop. Remaining devices are skipped. A device already removed may stay unregistered. Check its registration and profile in Partner Center. Reactivation does not resume a stopped move.</p>
    <p>Suspension immediately blocks portal access, including current sessions. Staff lose access to request processing and exports, quotations, Azure cost reports and customer invoices.</p>
    <p>The integration API blocks reads of this customer’s data. Automatic device and license syncs pause and webhooks skip this customer.</p>
    <p>Records, approvals and settings stay in place. Reactivation can restore access. Microsoft subscriptions, billing and app consent stay unchanged. Cost and invoice imports can still include this customer.</p>
  </>
}

export default function EndService({ customer, links, jobsEnabled, request, close, changeStatus }: Props) {
  const base = `/api/v1/admin/customers/${encodeURIComponent(customer.id)}/end-service`
  const query = useQuery({
    queryKey: ["end-service", customer.id], retry: false, gcTime: 0, refetchOnWindowFocus: false,
    queryFn: async ({ signal }) => {
      const response = await request(base, { signal: AbortSignal.any([signal, AbortSignal.timeout(15000)]), cache: "no-store" })
      if (!response.ok) throw new Error()
      const report: EndServiceReport = await response.json()
      if (report.customer.id !== customer.id) throw new Error()
      return report
    },
  })
  const data = query.isError ? undefined : query.data
  const c = data?.customer
  const suspended = customer.status === "suspended"
  const changed = c && c.status !== customer.status
  const [working, setWorking] = useState("")
  const [problem, setProblem] = useState<{ key: string; text: string }>()
  const busy = !!working
  const pending = useRef<AbortController | null>(null)
  useEffect(() => () => pending.current?.abort(), [])
  const message = (key: string) => problem?.key === key && <p className="field-error-text" role="alert">{problem.text}</p>

  async function confirm(step: Step) {
    if (!data?.confirmations || busy || query.isFetching) return
    const saved = data.confirmations.find(row => row.step === step)
    const controller = pending.current = new AbortController()
    setWorking(step)
    setProblem(undefined)
    try {
      const response = await request(base + "/confirmation", {
        method: "POST", signal: AbortSignal.any([controller.signal, AbortSignal.timeout(15000)]),
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ step, confirmed: !saved?.confirmed, revision: saved?.revision ?? null }),
      })
      if (response.status === 409) setProblem({ key: step, text: "Someone changed this step. Review the latest confirmation." })
      else if (!response.ok) throw new Error()
    } catch {
      setProblem({ key: step, text: "Could not confirm the change. Check the latest entry before trying again." })
    } finally {
      if (!controller.signal.aborted) await query.refetch()
      pending.current = null
      setWorking("")
    }
  }

  async function download(key: "requests" | "licenses") {
    if (busy) return
    setWorking(key)
    setProblem(undefined)
    try {
      // Closing the drawer or choosing Suspend lets a started download finish.
      const response = await request(key === "requests" ? requestExport(customer.id) : exportPath(customer.id, "all"), {
        cache: "no-store", signal: AbortSignal.timeout(60000),
      })
      if (!response.ok || !response.headers.get("content-type")?.startsWith("text/csv")) throw new Error()
      const link = document.createElement("a")
      link.href = URL.createObjectURL(await response.blob())
      link.download = key + ".csv"
      link.click()
      setTimeout(() => URL.revokeObjectURL(link.href), 1000)
    } catch {
      setProblem({ key, text: `Could not export ${key}. Open ${key === "requests" ? "Orders" : "Licenses"} and try a smaller selection.` })
    } finally {
      setWorking("")
    }
  }

  function row(label: string, href: string, value: ReactNode, children?: ReactNode) {
    return <li><div className={styles.line}>
      <a className="summary-link" href={href} onClick={href.startsWith("#") ? close : undefined}>{label}</a>
      <span>{value ?? unknown}</span>
    </div>{children}</li>
  }
  const { requests, devices, operations, subscriptions, people } = data ?? {}
  return <Drawer title="End service" close={close} footer={<>
    <Button variant="outline" disabled={busy || query.isFetching} onClick={() => { setProblem(undefined); void query.refetch() }}>
      {query.isFetching ? "Checking customer…" : "Refresh checks"}
    </Button>
    <Button variant={suspended ? "outline" : "destructive"} disabled={changed} onClick={changeStatus}>
      {suspended ? "Reactivate customer" : "Suspend customer"}
    </Button>
  </>}>
    <section className={styles.panel}>
      <p><strong>{customer.name}</strong>{data && <span className="table-secondary-text">Checked {formatDateTime(data.checkedAt)}</span>}</p>
      {query.isPending ? <p role="status">Checking open work and access…</p>
        : changed ? <p role="alert">The customer status changed. Reload the page before continuing.</p>
        : !data || Object.values(data).includes(null) ? <p role="alert" className="notice-banner notice-banner-warning">Could not check {data ? "some items" : "this customer"}. Refresh checks before relying on the results.</p> : null}
      {!query.isPending && <>
        <h3>Finish first</h3>
        {suspended ? <p>Requests and quotations are locked while this customer is suspended.</p>
          : data && openWork(data) && <p className="notice-banner notice-banner-warning">Work is still open. Finish requests and device operations before suspension. Download the records you need.</p>}
        <ul>
          {row("Orders", links.orders, requests && <>{requests.waiting} waiting · {requests.approved} approved{requests.other > 0 && ` · ${requests.other} to review`}</>)}
          {row("Change requests", links.changes, data?.changes != null ? `${data.changes} open` : null)}
          {row("Quotations", links.billing + "&tab=quotations", data?.quotations != null ? `${data.quotations} open` : null)}
          {row("Device operations", links.devices + "&tab=operations", operations && `${operations.running} running · ${operations.unknown} unknown`)}
          {row("Device sync", "#sync", data && devices && syncAge(data.checkedAt, devices.syncedAt,
            !!devices.failedAt && (!devices.syncedAt || Date.parse(devices.failedAt) > Date.parse(devices.syncedAt))))}
          {row("License sync", "#sync", data && syncAge(data.checkedAt, data.customer.licensesLastSyncSuccessAt, licenseSyncFailed(data.customer)))}
          {row("Subscriptions", links.subscriptions, subscriptions && (subscriptions.current ? `${subscriptions.active.length} active` : "Unknown · Check Partner Center"),
            subscriptions && <>
              {subscriptions.uncertain > 0 && <p>{subscriptions.uncertain} with an unknown status.</p>}
              {subscriptions.active.length > 0 && <details>
                <summary>{subscriptions.current ? "Term end dates" : "Last saved active subscriptions"} ({subscriptions.active.length})</summary>
                {subscriptions.active.map((item, index) => <p className={styles.line} key={index}><span>{item.name}</span><span>{termEnd(item.commitmentEndAt)}</span></p>)}
              </details>}
            </>)}
          {row("Microsoft invoices", links.billing + "&tab=invoices&view=history", data?.invoices != null ? data.invoices ? `${data.invoices} matched` : "None verified in STYRIMP" : null)}
          {row("Azure costs", links.billing + "&tab=azure", suspended ? "Report locked" : data?.azureCostMonths === 0 ? "None saved in STYRIMP" : data?.azureCostMonths != null
            ? `${data.azureCostMonths} ${data.azureCostMonths === 1 ? "month" : "months"} on file` : null)}
          {row("Customer invoices", links.billing + "&tab=customer-invoices", suspended ? "Invoices locked" :
            c?.accountingLinked === false ? "No accounting number" : "Unknown · Check accounting")}
        </ul>
        {!changed && <div className={styles.exports}>
          {(["requests", "licenses"] as const).map(key => (key !== "requests" || !suspended) &&
            <Button key={key} size="sm" variant="outline" aria-disabled={busy} onClick={() => void download(key)}>
              {working === key ? "Exporting…" : `Export ${key}`}
            </Button>)}
          {message("requests")}{message("licenses")}
        </div>}

        <h3>Turn off in STYRIMP</h3>
        <p>Revoke access that should stay closed after reactivation. Check who else uses shared connections.</p>
        <ul>
          {row("People", links.accessRequests, people && `${people.approved} approved · ${people.pending} pending`)}
          {row("Customer sign-in", "#sign-in", c && (onOff(c.portalSignInEnabled) + (c.accessHold ? " · Paused after restore" : suspended ? " · Suspended" : "")))}
          {row("Portal permissions", "#portal-access", c && `${visibleModules(c.allowedModules).length} permitted`)}
          {row("License requests", "#prices", c && orderModes[c.licensesCommerceMode]?.label)}
          {row("Automatic sync", "#sync", c && `Devices ${onOff(c.autopilotPartnerCenterSyncEnabled)} · Licenses ${onOff(c.licensesSyncEnabled)}`,
            <p className="table-secondary-text">Background jobs · {onOff(jobsEnabled)}{suspended && " · Customer syncs paused"}</p>)}
          {row("Enabled webhooks", links.notifications + "#webhooks", connections(data?.webhooks))}
          {row("Active API credentials", links.api, connections(data?.credentials))}
          {row("FLYTIMP", links.flytimp + "&setup=1", linked(data?.flytimp))}
          {row("Accounting number", links.accounting, linked(c?.accountingLinked))}
        </ul>

        <h3>Do at Microsoft</h3>
        <p>Check each item in the correct directory. Confirmations record your review here. They make no changes at Microsoft.</p>
        <p className="table-secondary-text">Customer tenant <span className="detail-mono">{customer.tenantId}</span></p>
        <ul>{externalSteps.map(([step, label, href]) => {
          const saved = data?.confirmations?.find(item => item.step === step)
          const action = saved?.confirmed ? "Undo confirmation" : "Confirm review"
          return <li key={step}>
            <a className="summary-link" href={href} target="_blank" rel="noreferrer">{label}</a>
            <div className={styles.line}>
              <span role="status">{!data?.confirmations ? unknown : saved?.confirmed
                ? `Confirmed by ${saved.by || "Unknown"} on ${formatDateTime(saved.at)}` : "Unknown"}</span>
              {data?.confirmations && <Button variant="outline" size="sm" aria-disabled={busy || query.isFetching} aria-label={action + " · " + label}
                onClick={() => void confirm(step)}>{working === step ? "Saving…" : action}</Button>}
            </div>
            {message(step)}
          </li>
        })}</ul>
      </>}
      <h3>{suspended ? "Before reactivation" : "Suspend last"}</h3>
      <SuspensionEffects />
    </section>
  </Drawer>
}
