"use client"

import { useEffect, useId, useRef, useState } from "react"
import { Bell, CircleCheck, RefreshCw, X } from "lucide-react"
import { OverlayGuard, OverlayGuardContext } from "@/components/ui/overlay-guard"
import { useBackdropDismiss } from "@/components/ui/useBackdropDismiss"
import { useSecretWarnings } from "./client-secrets/ClientSecretExpiryWarning"
import { CLIENT_SECRET_LABELS, type ClientSecretsResponse } from "@/types/client-secrets"
import { secretProblem } from "@/lib/client-secrets/presentation"
import { useSoftwareAlerts } from "./Software"
import { buildLinks, type NavigationInput } from "@/lib/navigation"
import { AttentionRows, SilencedRows } from "@/components/AttentionList"
import { splitSilenced, useSilencedAlerts } from "@/lib/silenced-alerts"
import { overviewDate, recoveryAttention, storedAttention, type AttentionSnapshot } from "@/lib/overview-attention"

type Props = {
  previewSecrets?: ClientSecretsResponse
  scope: NavigationInput
  name?: string | null
  overview?: AttentionSnapshot
  unavailable?: boolean
}

export default function AttentionPanel({ scope, name, overview, unavailable, previewSecrets }: Props) {
  const panel = useRef<HTMLDialogElement>(null)
  const { props: dismiss, registry } = useBackdropDismiss({ close: () => panel.current?.close() })
  const bell = useRef<HTMLButtonElement>(null)
  const id = useId()
  const [open, setOpen] = useState(false)
  const [refresh, setRefresh] = useState(0)
  const [result, setResult] = useState<AttentionSnapshot | null>()
  const [loading, setLoading] = useState(false)
  const { customerId, variant, preview } = scope
  const admin = scope.roles.includes("Partner.Admin")
  const path = customerId ? `/api/v1/customers/${encodeURIComponent(customerId)}/attention` : "/api/v1/admin/attention"
  const blocked = unavailable || (variant === "customer" && !customerId)
  const snapshot = overview ?? result
  const failed = blocked || snapshot === null || (preview && !overview)
  const { silenced, silence, restore, loading: pending, saving, error } = useSilencedAlerts()
  const links = buildLinks(scope)
  const canManage = admin && variant === "admin"
  const { warnings } = useSecretWarnings(canManage && !preview, canManage && preview ? previewSecrets : undefined)
  const alerts = useSoftwareAlerts([...(snapshot?.items ?? []), ...warnings.map(item => ({
    id: "app-" + item.key, state: item.expired || item.unreadable ? "error" as const : "attention" as const,
    text: CLIENT_SECRET_LABELS[item.key] + " client secret " + secretProblem(item) + ".",
    href: links.clientSecrets, action: "Open app registrations", transient: true as const,
  }))])
  const { shown: items, hidden } = splitSilenced(pending ? [] : alerts, silenced)
  const count = items.length
  const urgent = items.some(item => item.state === "error")

  useEffect(() => {
    if (overview || blocked || preview) return
    const controller = new AbortController()
    async function read() {
      try {
        const response = await fetch(path, { cache: "no-store", signal: controller.signal })
        if (!response.ok) {
          if (!admin || variant !== "admin" || customerId) throw new Error("Alerts unavailable.")
          const { accessPaused } = await response.json()
          if (accessPaused !== true && accessPaused !== null) throw new Error("Alerts unavailable.")
          const links = buildLinks({ variant, roles: ["Partner.Admin"] })
          if (!controller.signal.aborted) setResult({ items: [recoveryAttention(links, accessPaused), {
            id: "alerts-unavailable", state: "error", transient: true, text: "Other alerts could not be loaded. Refresh alerts.",
            href: links.attention, action: "Open Overview",
          }] })
          return
        }
        const data = storedAttention(await response.json(), { customerId, variant, roles: admin ? ["Partner.Admin"] : [] })
        if (!controller.signal.aborted) setResult(data)
      } catch {
        if (!controller.signal.aborted) setResult(null)
      } finally {
        if (!controller.signal.aborted) setLoading(false)
      }
    }
    void read()
    return () => controller.abort()
  }, [path, customerId, variant, admin, overview, preview, blocked, refresh])

  useEffect(() => {
    if (overview || blocked || preview) return
    const refreshRequests = () => setRefresh(value => value + 1)
    window.addEventListener("requests-changed", refreshRequests)
    return () => window.removeEventListener("requests-changed", refreshRequests)
  }, [overview, blocked, preview])

  function reload() {
    setLoading(true)
    setRefresh(value => value + 1)
  }

  return <>
    <button type="button" className="topbar-button" aria-label={failed ? "Needs your attention, alerts unavailable" : count ? `Needs your attention: ${count}` : "Needs your attention"}
      aria-haspopup="dialog" aria-controls={id} aria-expanded={open} ref={bell} title="Needs your attention"
      onClick={() => {
        bell.current?.focus({ preventScroll: true })
        panel.current?.showModal()
        setOpen(true)
        if (!overview && !blocked && !preview) reload()
      }}>
      <Bell aria-hidden="true" />
      {failed || count ? <span className="topbar-count" data-urgent={urgent || failed || undefined} aria-hidden="true">{failed ? "!" : count}</span> : null}
    </button>
    <dialog ref={panel} id={id} className="attention-panel" aria-labelledby={`${id}-heading`}
      onClose={() => {
        setOpen(false)
        bell.current?.focus({ preventScroll: true })
      }}
      {...dismiss} onClick={event => {
        if ((event.target as Element).closest("a")) event.currentTarget.close()
        else dismiss.onClick(event)
      }}>
      <OverlayGuardContext value={registry}>
        <OverlayGuard busy={saving} dirty={false} />
      <div className="attention-header">
        <div><h2 id={`${id}-heading`}>Needs your attention</h2><p>{name || (blocked ? "Customer unavailable" : customerId ? "Selected customer" : "All customers")}</p></div>
        <button type="button" className="topbar-button" onClick={() => panel.current?.close()} aria-label="Close alerts" autoFocus><X aria-hidden="true" /></button>
      </div>
      <div className="attention-body" aria-busy={loading || pending}>
        {error && <p role="alert" className="field-error-text">{error}</p>}
        {loading || pending || (!snapshot && !failed) ? <p role="status">Checking for alerts…</p>
          : failed ? <p role="alert">{blocked ? "Alerts could not be loaded. Choose an available customer on Overview." : "Alerts could not be loaded. Check your connection and refresh alerts."}</p>
          : <>
            {!customerId ? <AttentionRows items={items} named silence={silence} /> : (["error", "attention"] as const).map(state => {
              const rows = items.filter(item => item.state === state)
              if (!rows.length) return null
              return <section key={state}>
                <h3>{state === "error" ? "Needs action" : "For review"} <span>({rows.length})</span></h3>
                <AttentionRows items={rows} silence={silence} />
              </section>
            })}
            {snapshot?.missingInventory ? <p role="status">Some device inventory has no saved copy. Open Devices to check the inventory.</p>
              : !count && !hidden.length ? <p role="status"><CircleCheck className="state-icon is-ok" aria-hidden="true" />Nothing needs your attention</p> : null}
            <SilencedRows items={hidden} named={!customerId} silenced={silenced} restore={restore} />
          </>}
      </div>
      <div className="attention-footer">
        {snapshot?.readAt ? <p>{snapshot.stored ? "Read from storage" : "Overview read"} <time dateTime={snapshot.readAt}>{overviewDate(snapshot.readAt)}</time></p> : null}
        <a className="summary-link" href={links.attention}>Open Overview</a>
        {!overview && !preview && !blocked ? <button className="ui-button ui-button-outline ui-button-size-sm" type="button" aria-disabled={loading} onClick={() => { if (!loading) reload() }}><RefreshCw aria-hidden="true" />Refresh alerts</button> : null}
      </div>
      </OverlayGuardContext>
    </dialog>
  </>
}
