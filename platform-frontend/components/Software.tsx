"use client"

import { createContext, useContext, useSyncExternalStore, type ReactNode } from "react"
import { liveAttention, windowChanges, type AttentionItem } from "@/lib/overview-attention"
import { seenChanges, subscribeSeen } from "@/lib/reducible-seats"
import { useServerNow } from "@/lib/server-clock"
import { useQuery } from "@tanstack/react-query"
import { CircleAlert, CircleCheck, CircleMinus, CircleX } from "lucide-react"
import { Button } from "@/components/ui/button"
import type { connectionLabels } from "./FlytimpStatus"
import { formatDateTime } from "@/lib/datetime"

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
  ready?: boolean
  readyReason?: string | null
  state?: keyof typeof connectionLabels
  portalVisible?: boolean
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

export function useSoftware(id: string, partner: boolean, request: typeof fetch, fixture?: SoftwareStatus, storedOnly = false) {
  const path = partner ? `/api/v1/admin/customers/${encodeURIComponent(id)}/flytimp${storedOnly ? "?storedOnly=true" : ""}` : `/api/v1/customers/${encodeURIComponent(id)}/software`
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

const SoftwareContext = createContext<{ data?: SoftwareStatus | null; isError: boolean; href?: string; issue?: AttentionItem }>({ isError: false })

export function SoftwareOverview({ id, partner, href, fixture, children }: {
  id: string; partner: boolean; href?: string; fixture?: SoftwareStatus; children: ReactNode
}) {
  const { data, isError } = useSoftware(id, partner, fetch, fixture, partner)
  const report = data?.summary
  const failed = isError || data?.unavailable
  const issue: AttentionItem | undefined = id && (isError || data?.linked !== false) && (failed || report?.attention || report?.openIssues) ? {
    id: `${id}:software:${failed ? "unavailable" : data?.summaryAt}`, state: failed ? "error" : "attention",
    transient: failed ? true : undefined,
    text: failed ? "Software reporting is unavailable. Try again later." : "Software updates need attention.",
    href: href ?? "#software", action: href ? "Review software" : "View software status",
  } : undefined
  return <SoftwareContext.Provider value={{ data, isError, href, issue }}>{children}</SoftwareContext.Provider>
}

export function useSoftwareAlerts(source: AttentionItem[]) {
  const { issue } = useContext(SoftwareContext)
  // A live read of an end of term on this page changes the alert that names it.
  useSyncExternalStore(subscribeSeen, seenChanges, () => 0)
  // Return window alerts hold only as long as their deadlines and their sync are current, also while the page stays open.
  const now = useServerNow(source.find(item => item.live)?.live?.facts.readAt, windowChanges(source))
  const items = liveAttention(source, now)
  if (!issue) return items
  return issue.state === "error" ? [issue, ...items] : [...items, issue]
}

export function SoftwareTopic() {
  const { data, isError, href } = useContext(SoftwareContext)
  if (!isError && (!data || data.linked === false)) return null
  const report = data?.summary
  const failed = isError || data?.unavailable
  const attention = report?.attention || report?.openIssues
  const healthy = report?.total && report.healthy === report.total && report.openIssues === 0
  const [Icon, title, tone] = failed ? [CircleX, "Report unavailable", "is-error"] as const
    : attention ? [CircleAlert, "Needs attention", "is-attention"] as const
    : healthy ? [CircleCheck, "Healthy", "is-ok"] as const : [CircleMinus, report && report.total !== 0 ? "Not confirmed" : "No data yet", ""] as const
  return <li id="software" tabIndex={-1}>
    <Icon className={`state-icon ${tone}`} aria-hidden="true" />
    <span>Software</span>
    {href ? <a href={href} aria-label={`Software: ${title}`}>{title}</a> : <strong>{title}</strong>}
    <span>{report ? counts(report) : failed ? "Try again later." : "Waiting for a report."}
      {report?.openIssues ? <> · {report.openIssues} open update {report.openIssues === 1 ? "issue" : "issues"}</> : null}
      {report ? <> · Reported {formatDateTime(report.newestReportAt, "at an unknown time")}</> : null}
      {data?.refreshing ? " · Checking..." : null}</span>
  </li>
}

export function SoftwareSummary({ data, settings, disabled, refresh }: {
  data: SoftwareStatus; settings: string; disabled: boolean; refresh: () => void
}) {
  const report = data.summary
  return <>
    <div className="customers-section-heading">
      <h3>{data.flytimpCustomerName}</h3>
      <a className="summary-link" href={data.baseUrl} target="_blank" rel="noreferrer">Open FLYTIMP</a>
    </div>
    <div>
      <p>{report ? `${report.total ?? "Unknown"} ${report.total === 1 ? "app" : "apps"} · ${counts(report)} · ${report.openIssues ?? "Unknown"} open update ${report.openIssues === 1 ? "issue" : "issues"}` : "No data yet"}</p>
      <p className="table-secondary-text">Newest report {formatDateTime(report?.newestReportAt, "unknown")}</p>
    </div>
    {report?.apps?.length ? <details>
      <summary>App status ({report.apps.length} shown)</summary>
      <ul className="overview-rows">{report.apps.map((app, index) => <li className="overview-row" key={index}>
        <span>{app.name}</span><span className="overview-row-end">{app.issue ?? (app.state === "healthy" ? "Healthy" : "Unknown")}</span>
      </li>)}</ul>
    </details> : null}
    <div className="customers-section-heading">
      <Button size="sm" variant="outline" disabled={disabled || data.refreshing} onClick={refresh}>{data.refreshing ? "Checking..." : "Refresh software"}</Button>
      <a className="summary-link" href={settings}>Manage in Settings</a>
    </div>
  </>
}
