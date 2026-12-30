"use client"

import { useState } from "react"
import PortalShell from "@/components/PortalShell"
import { Button } from "@/components/ui/button"
import { moduleLabels, type ModuleKey } from "@/lib/customers"
import type { MeResponse } from "@/types/modules"

export type ModuleOption = { key: ModuleKey; enabled: boolean }

const descriptions: Record<ModuleKey, string> = {
  autopilot: "Autopilot devices, Device Groups and registration tools.",
  licenses: "The catalogue, subscriptions and license orders.",
  azure: "Azure plans, subscriptions and the Azure request form.",
  costs: "License estimates and renewal dates.",
  invoices: "Invoices, credit notes, open amounts and PDF downloads.",
  "azure-costs": "Azure usage estimates by subscription and service.",
  prices: "Prices in the license catalogue and quotations.",
  "change-requests": "People with the right to request changes can ask your partner for users, licenses, shared mailboxes and groups. Your partner makes each change by hand.",
}

export default function PortalModules({ me, initial, fallback, preview = false }: {
  fallback?: { licensesEnabled: boolean; azureEnabled: boolean; billingEnabled: boolean; pricesEnabled?: boolean; changesEnabled?: boolean; autopilotEnabled?: boolean }
  me: MeResponse; initial: ModuleOption[] | null; preview?: boolean
}) {
  const [saved, setSaved] = useState(initial ?? [])
  const [draft, setDraft] = useState(saved)
  const [status, setStatus] = useState<"idle" | "saving" | "saved" | "error" | "conflict">("idle")
  const enabled = (key: ModuleKey) => saved.some(item => item.key === key && item.enabled)
  const changed = draft.some(item => item.enabled !== enabled(item.key))
  const busy = status === "saving"
  const conflict = status === "conflict"

  async function save() {
    setStatus("saving")
    try {
      let result = draft
      if (!preview) {
        const response = await fetch(`/api/v1/customers/${encodeURIComponent(me.customerId!)}/modules`, {
          method: "PUT", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ original: saved, enabledModules: draft.filter(item => item.enabled).map(item => item.key) }),
        })
        if (response.status === 409) return setStatus("conflict")
        if (!response.ok) throw new Error()
        result = await response.json()
      }
      setSaved(result)
      setDraft(result)
      setStatus("saved")
      if (!preview) window.dispatchEvent(new Event("requests-changed"))
    } catch {
      setStatus("error")
    }
  }

  return <PortalShell variant="customer" active="settings" me={me} preview={preview}
    {...(!initial ? fallback : { licensesEnabled: enabled("licenses"), azureEnabled: enabled("azure"),
      billingEnabled: enabled("costs") || enabled("azure-costs") || enabled("invoices"), autopilotEnabled: enabled("autopilot") })}
    pricesEnabled={initial ? enabled("prices") : fallback?.pricesEnabled}
    changesEnabled={me.mayRequestChanges === true && (initial ? enabled("change-requests") : fallback?.changesEnabled === true)}
    title="Portal modules" subtitle="Turning off a module hides it from everyone in your organisation, including you. Your partner’s services continue unchanged. People still receive decision emails for requests they submitted.">
    {!initial ? <p role="alert" className="notice-banner notice-banner-error">Portal modules could not be loaded. <Button variant="outline" onClick={() => window.location.reload()}>Try again</Button></p>
      : !saved.length ? <div className="empty-panel">Your partner has not enabled any modules. Contact your partner to request access.</div>
      : <div className="portal-page-stack">
        <section className="overview-panel">
          <div className="overview-panel-title"><h2>Available to your organisation</h2></div>
          <div className="customer-panel"><div className="customers-toggle-list">
            {draft.map(({ key, enabled }) => <label key={key} className="customers-toggle-row">
              <span><span className="customers-toggle-title">{moduleLabels[key]}</span>
                <span id={key} className="table-secondary-text">{descriptions[key]}</span></span>
              <input className="customers-switch" type="checkbox" role="switch" checked={enabled} disabled={busy || conflict}
                aria-label={moduleLabels[key]} aria-describedby={key} onChange={() => {
                  setStatus("idle")
                  setDraft(draft.map(item => item.key === key ? { key, enabled: !enabled } : item))
                }} />
            </label>)}
          </div></div>
        </section>
        <div className="customers-section-heading">
          <Button type="button" disabled={!changed || busy || conflict} onClick={save}>{busy ? "Saving modules..." : "Save modules"}</Button>
          <Button variant="outline" disabled={!changed || busy} onClick={() => { setDraft(saved); if (!conflict) setStatus("idle") }}>Cancel</Button>
          {status === "saved" && <p role="status">Portal modules saved.</p>}
          {conflict && <p role="alert" className="field-error-text">The modules changed in the meantime. Reload the page and choose again.{" "}
            <button type="button" className="summary-link" onClick={() => window.location.reload()}>Reload page</button></p>}
          {status === "error" && <p role="alert" className="field-error-text">Could not confirm your changes. Reload the page to check access before trying again.</p>}
        </div>
      </div>}
  </PortalShell>
}
