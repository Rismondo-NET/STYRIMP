"use client"

import { useQuery } from "@tanstack/react-query"
import { CircleAlert, CircleCheck, CircleMinus, CircleX } from "lucide-react"
import { useState } from "react"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { formatDate, formatDateTime, viennaDayNumber } from "@/lib/datetime"

type Summary = {
  total: number | null
  healthy: number | null
  attention: number | null
  unknown: number | null
  openIssues: number | null
  newestReportAt: string | null
  apps: { name: string; state: string; issue: string | null }[] | null
}
export type SoftwareStatus = {
  linked?: boolean
  summary: Summary | null
  summaryAt: string | null
  unavailable: boolean
  refreshing: boolean
  userErrorReason?: string
  baseUrl?: string
  flytimpCustomerName?: string
  showToCustomer?: boolean
  credentialExpiresAt?: string
}

function useSoftware(id: string, partner: boolean, request: typeof fetch, fixture?: SoftwareStatus) {
  const path = partner ? `/api/v1/admin/customers/${encodeURIComponent(id)}/flytimp` : `/api/v1/customers/${encodeURIComponent(id)}/software`
  const query = useQuery({
    queryKey: ["software", path],
    queryFn: async ({ signal }): Promise<SoftwareStatus | null> => {
      if (fixture) return fixture
      const response = await request(path, { cache: "no-store", signal })
      if (!partner && response.status === 404) return null
      if (!response.ok) throw new Error("Could not load software reporting. Reload the page.")
      return response.json()
    },
    retry: false, gcTime: 0,
    refetchInterval: query => query.state.data?.refreshing ? 2500 : false,
  })
  return { ...query, path }
}

function counts(summary: Summary) {
  return `${summary.healthy ?? "Unknown"} healthy · ${summary.attention ?? "Unknown"} ${summary.attention === 1 ? "needs" : "need"} attention${summary.unknown === 0 ? "" : ` · ${summary.unknown ?? "Unknown"} unconfirmed`}`
}

export function SoftwareTopic({ id, partner, href, fixture }: { id: string; partner: boolean; href?: string; fixture?: SoftwareStatus }) {
  const { data, isError } = useSoftware(id, partner, fetch, fixture)
  if (!isError && (!data || data.linked === false)) return null
  const report = data?.summary
  const failed = isError || data?.unavailable
  const attention = report?.attention || report?.openIssues
  const healthy = report?.total && report.healthy === report.total && report.openIssues === 0
  const [Icon, title, tone] = failed ? [CircleX, "Report unavailable", "is-error"] as const
    : attention ? [CircleAlert, "Needs attention", "is-attention"] as const
    : healthy ? [CircleCheck, "Healthy", "is-ok"] as const : [CircleMinus, report && report.total !== 0 ? "Not confirmed" : "No data yet", ""] as const
  return <li>
    <Icon className={`state-icon ${tone}`} aria-hidden="true" />
    <span>Software</span>
    {href ? <a href={href}>{title}</a> : <strong>{title}</strong>}
    <span>{report ? counts(report) : failed ? "Try again later." : "Waiting for a report."}
      {report?.openIssues ? <> · {report.openIssues} open update {report.openIssues === 1 ? "issue" : "issues"}</> : null}
      {report ? <> · Reported {formatDateTime(report.newestReportAt, "at an unknown time")}</> : null}
      {data?.refreshing ? " · Checking..." : null}</span>
  </li>
}

export function SoftwareSettings({ id, request, suspended }: { id: string; request: typeof fetch; suspended: boolean }) {
  const { data, path, isError, refetch } = useSoftware(id, true, request)
  const [editing, setEditing] = useState(false)
  const [confirm, setConfirm] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const [today] = useState(() => viennaDayNumber(Date.now()))
  if (isError) return <p role="alert">Could not load software reporting. Reload the page.</p>
  if (!data) return <p>Loading software reporting...</p>
  const report = data.summary
  const expiry = data.credentialExpiresAt
  const days = expiry ? viennaDayNumber(Date.parse(expiry)) - today : null

  async function change(method: string, suffix = "", body?: object) {
    setBusy(true)
    setError("")
    setNotice("")
    try {
      const result = await request(path + suffix, { method, cache: "no-store",
        ...(body && { headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }) })
      if (!result.ok) {
        setError((await result.json()).message || "Could not save the connection. Reload the page.")
        return
      }
      if (method === "DELETE") setNotice("FLYTIMP unlinked. Revoke the credential in FLYTIMP too.")
      setEditing(false)
      await refetch()
    } catch {
      setError("Could not confirm the result. Reload the page before trying again.")
    } finally {
      setConfirm(false)
      setBusy(false)
    }
  }

  return <>
    {notice && <p role="status">{notice}</p>}
    {error && <p role="alert" className="field-error-text">{error}</p>}
    {data.linked && <>
      <div className="customers-section-heading">
        <h3>{data.flytimpCustomerName}</h3>
        <a className="summary-link" href={data.baseUrl} target="_blank" rel="noreferrer">Open FLYTIMP</a>
      </div>
      {data.userErrorReason && <p role="alert" className="field-error-text">{data.userErrorReason}</p>}
      <div>
        <p>{report ? `${report.total ?? "Unknown"} ${report.total === 1 ? "app" : "apps"} · ${counts(report)} · ${report.openIssues ?? "Unknown"} open update ${report.openIssues === 1 ? "issue" : "issues"}` : "No data yet"}</p>
        <p className="table-secondary-text">Newest report {formatDateTime(report?.newestReportAt, "unknown")} · Last read {formatDateTime(data.summaryAt, "unknown")}</p>
        {days !== null && <p className={days <= 30 ? "field-error-text" : "table-secondary-text"}>
          Credential {days < 0 ? "expired" : "expires"} {formatDate(expiry)}.{days <= 30 && " Replace it in FLYTIMP and here."}</p>}
      </div>
      {report?.apps?.length ? <details>
        <summary>App status ({report.apps.length} shown)</summary>
        <ul className="overview-rows">{report.apps.map((app, index) => <li className="overview-row" key={index}>
          <span>{app.name}</span><span className="overview-row-end">{app.issue ?? (app.state === "healthy" ? "Healthy" : "Unknown")}</span>
        </li>)}</ul>
      </details> : null}
      <label className="customers-toggle-row">
        <span className="customers-toggle-title">Show to customer</span>
        <input className="customers-switch" type="checkbox" role="switch" checked={!!data.showToCustomer} disabled={busy}
          onChange={event => void change("PUT", "/visibility", { showToCustomer: event.target.checked })} />
      </label>
      {!editing && <div className="customers-section-heading">
        <Button size="sm" variant="outline" disabled={busy || suspended || data.refreshing} onClick={() => void change("POST", "/refresh")}>{data.refreshing ? "Checking..." : "Refresh software"}</Button>
        <Button size="sm" variant="outline" disabled={busy || suspended} onClick={() => setEditing(true)}>Replace credential</Button>
        <Button size="sm" variant="ghost" className="customers-danger-action" disabled={busy} onClick={() => setConfirm(true)}>Unlink FLYTIMP</Button>
      </div>}
    </>}
    {(!data.linked || editing) && <form className="customer-column" onSubmit={event => {
      event.preventDefault()
      const fields = new FormData(event.currentTarget)
      void change("PUT", "", { baseUrl: fields.get("address"), credential: fields.get("credential"), credentialExpiresAt: fields.get("expiry") || null })
    }}>
      <p className="table-secondary-text">In FLYTIMP under Automation &gt; API access &amp; reviews, create a credential for this customer with only reporting:read and update-health:read.</p>
      <label className="customer-field"><span className="field-label">FLYTIMP address</span>
        <input className="ui-input" name="address" type="url" required defaultValue={data.baseUrl ?? ""} placeholder="https://software.example.com" /></label>
      <label className="customer-field"><span className="field-label">Credential</span>
        <input className="ui-input" name="credential" type="password" autoComplete="new-password" required maxLength={4096} /></label>
      <label className="customer-field"><span className="field-label">Expiry date (optional)</span>
        <input className="ui-input" name="expiry" type="date" /></label>
      <div className="customers-section-heading">
        <Button type="submit" disabled={busy || suspended}>{busy ? "Checking connection..." : editing ? "Replace credential" : "Link FLYTIMP"}</Button>
        {editing && <Button type="button" variant="ghost" disabled={busy} onClick={() => setEditing(false)}>Cancel</Button>}
      </div>
    </form>}
    {confirm && <Modal title="Unlink FLYTIMP" description={data.flytimpCustomerName ?? ""} isBusy={busy} onClose={() => setConfirm(false)}
      footer={<><Button variant="ghost" disabled={busy} onClick={() => setConfirm(false)}>Cancel</Button>
        <Button variant="destructive" disabled={busy} onClick={() => void change("DELETE")}>Unlink FLYTIMP</Button></>}>
      <p>This removes the report and saved credential. Revoke the credential in FLYTIMP too.</p>
    </Modal>}
  </>
}
