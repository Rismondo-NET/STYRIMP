"use client"

import { useSearchParams } from "next/navigation"
import { ShieldCheck } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import SettingsNav from "@/components/SettingsNav"
import { Badge } from "@/components/ui/badge"
import { formatDateTime } from "@/lib/datetime"
import { buildConsoleLinks, buildLinks } from "@/lib/navigation"

const destinations = {
  clientSecrets: "App registrations", notifications: "Notifications", webhooks: "Webhooks",
  backups: "Backups", recovery: "Access recovery", accessRequests: "Access requests", api: "API access",
}

export type SecurityCheck = {
  id: string
  name: string
  result: "Action needed" | "Not known" | "Passed"
  scope: string
  readAt: string
  evidence: string
  nextStep: string
  destination: keyof typeof destinations
}

function result(row: SecurityCheck) {
  return <Badge variant={row.result === "Passed" ? "success" : row.result === "Action needed" ? "pending" : "neutral"}>{row.result}</Badge>
}

export default function SecurityChecks({ initial, preview = false }: { initial: SecurityCheck[] | null; preview?: boolean }) {
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: useSearchParams().get("customerId"), preview })
  // The counts cover all customers, so this list must too.
  const { accessRequests } = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
  const paths = { ...links, accessRequests, webhooks: links.notifications + "#webhooks" }
  return <div className="portal-page-stack">
    <header className="portal-page-title"><div><h1>Security checks</h1>
      <p>These checks cover this STYRIMP installation and customer access here. They do not assess customers’ Microsoft tenants.</p>
    </div></header>
    <SettingsNav active="securityChecks" preview={preview} />
    {!initial?.length ? <p role="alert">Could not load security checks. Reload the page to try again.</p> :
      <SettingsInventory<SecurityCheck> table="security-checks" label="Security checks" noun="checks" category="Result"
        rows={initial} status={row => row.result} icon={<ShieldCheck size={20} aria-hidden="true" />} secondary={row => row.scope}
        columns={[
          { key: "name", label: "Check", width: 280, min: 165, max: 480, text: row => row.name },
          { key: "result", label: "Result", width: 160, min: 140, max: 260, text: row => row.result, cell: result },
          { key: "evidence", label: "Evidence", width: 340, min: 210, max: 560, text: row => row.evidence },
        ]}
        details={row => <>
          <div><span>Result</span>{result(row)}</div>
          <div><span>Scope</span>{row.scope}</div>
          <div><span>Read at (Vienna)</span>{formatDateTime(row.readAt)}</div>
          <h3>Evidence</h3><p>{row.evidence}</p>
          {row.result !== "Passed" && <><h3>Next step</h3><p>{row.nextStep}</p></>}
          <a className="summary-link" href={paths[row.destination]}>Open {destinations[row.destination]}</a>
        </>} />}
  </div>
}
