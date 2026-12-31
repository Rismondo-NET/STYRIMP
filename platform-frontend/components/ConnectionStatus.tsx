"use client"

import { useState } from "react"
import { useSearchParams } from "next/navigation"
import { Activity, RefreshCw } from "lucide-react"
import { SettingsInventory } from "@/components/inventory/SettingsInventory"
import SettingsNav from "@/components/SettingsNav"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { formatDateTime } from "@/lib/datetime"
import {
  connectionLinks, connectionRows, destinations, stateVariant, statusPath, type Connection, type ConnectionReport,
} from "@/lib/connection-status"

function state({ status }: Connection) {
  return <Badge variant={stateVariant(status.state)}>{status.state}</Badge>
}

export default function ConnectionStatus({ initial, previewResult }: { initial: ConnectionReport | null; previewResult?: ConnectionReport }) {
  const preview = !!previewResult
  const links = connectionLinks(useSearchParams().get("customerId"), preview)
  const [report, setReport] = useState(initial)
  const [busy, setBusy] = useState(false)
  const rows = connectionRows(report)

  async function refresh() {
    if (previewResult) {
      setReport(previewResult)
      return
    }
    setBusy(true)
    try {
      const response = await fetch(statusPath, { cache: "no-store" })
      const data = response.ok ? await response.json() : null
      setReport(Array.isArray(data?.rows) ? data : null)
    } catch { setReport(null) }
    finally { setBusy(false) }
  }

  return <div className="portal-page-stack">
    <header className="portal-page-title"><div><h1>Connection status</h1>
      <p role="status">All customers{report && <> · Read {formatDateTime(report.readAt)} (Vienna)</>}</p>
    </div>
      <Button variant="outline" type="button" disabled={busy} onClick={refresh}>
        <RefreshCw size={16} aria-hidden="true" />{busy ? "Refreshing status…" : "Refresh status"}
      </Button>
    </header>
    <SettingsNav active="connectionStatus" preview={preview} />
    {!rows ? <p role="alert">Could not read connection status. Refresh the list to try again.</p> :
      !rows.length ? <p className="empty-panel">No saved results yet. Review your connections in Settings.</p> :
      <SettingsInventory table="connection-status" label="Connection status" noun="connections" category="State"
        rows={rows} status={row => row.status.state} icon={<Activity size={20} aria-hidden="true" />}
        secondary={row => destinations[row.destination]}
        columns={[
          { key: "name", label: "Connection", width: 270, min: 165, max: 480, text: row => row.name },
          { key: "state", label: "State", width: 170, min: 145, max: 260, text: row => row.status.state, cell: state },
          { key: "success", label: "Last success", width: 185, min: 155, max: 300,
            text: row => formatDateTime(row.status.lastSuccessAt, "Not recorded"), sort: row => row.status.lastSuccessAt },
          { key: "reason", label: "Reason", width: 365, min: 210, max: 600, text: row => row.status.reason },
        ]}
        details={row => {
          const { lastSuccessAt, expiresAt, reason, nextStep, affected, affectedCount } = row.status
          return <>
            <div><span>State</span>{state(row)}</div>
            <div><span>Last success (Vienna)</span>{formatDateTime(lastSuccessAt, "Not recorded")}</div>
            {expiresAt && <div><span>Recorded expiry (Vienna)</span>{formatDateTime(expiresAt)}</div>}
            <h3>Reason</h3><p>{reason}</p>
            {!!affected?.length && <><h3>Affected ({affectedCount})</h3>
              <ul style={{ overflowWrap: "anywhere" }}>{affected.map((item, index) => <li key={index}>{item.name} · {item.reason}</li>)}</ul>
              {affectedCount != null && affectedCount > affected.length && <p>Showing the first {affected.length} of {affectedCount}.</p>}
            </>}
            <h3>Next step</h3><p>{nextStep}</p>
            <a className="summary-link" href={links[row.destination]}>Open {destinations[row.destination]}</a>
          </>
        }} />}
  </div>
}
