"use client"

import { useSoftwareAlerts } from "./Software"
import { useState } from "react"
import { BellOff, ChevronRight, CircleAlert, CircleCheck, CircleX } from "lucide-react"
import { attentionGroups, overviewDate, type AttentionItem } from "@/lib/overview-attention"
import { preferenceId, silenceChoices, splitSilenced, useSilencedAlerts, type Silenced } from "@/lib/silenced-alerts"

type ListProps = {
  items: readonly AttentionItem[]
  /** Names the customer in lists across customers. */
  named?: boolean
  silence?: (id: string, days: number | null) => void
}

export function AttentionRows({ items, named, silence }: ListProps) {
  const [choosing, setChoosing] = useState<string | null>(null)
  if (named) return attentionGroups(items).map(group => <section key={group.key} className="attention-group">
    <h3>{group.name} <span>({group.items.length})</span></h3>
    <AttentionRows items={group.items} silence={silence} />
  </section>)
  return <ul className="overview-rows attention-rows">{items.map((item) => {
    const Icon = item.state === "error" ? CircleX : CircleAlert
    const open = choosing === item.id
    return <li key={item.id}>
      <a className="overview-row-link" href={item.href}>
        <Icon className={item.state === "error" ? "state-icon is-error" : "state-icon is-attention"} role="img" aria-label={item.state === "error" ? "Problem" : "Needs attention"} />
        <span>{item.customer && <span className="sr-only">{item.customer} </span>}{item.text}
          {item.inventoryNote && <small>{item.inventoryNote}</small>}
          <span>{item.action}</span>
        </span>
        <ChevronRight aria-hidden="true" />
      </a>
      {silence && !item.transient ? <button type="button" className="attention-silence" aria-expanded={open} aria-label={`Silence alert: ${item.customer ? item.customer + " · " : ""}${item.text}`} title="Silence alert"
        onClick={() => setChoosing(open ? null : item.id)}><BellOff aria-hidden="true" /></button> : null}
      {open && silence ? <div className="attention-choices" role="group" aria-label="Silence this alert for you">
        <span>Silence for you</span>
        {silenceChoices.map(({ label, days }) => <button key={label} type="button" className="ui-button ui-button-outline ui-button-size-sm"
          onClick={() => { setChoosing(null); silence(item.id, days) }}>{label}</button>)}
      </div> : null}
    </li>
  })}</ul>
}

export function SilencedRows({ items, named, silenced, restore }: Omit<ListProps, "silence"> & { silenced: Silenced; restore?: (id: string) => void }) {
  if (!items.length) return null
  return <details className="attention-silenced">
    <summary>Silenced ({items.length})</summary>
    <ul className="overview-rows">{items.map((item) => {
      const until = silenced[preferenceId(item.id)]
      return <li key={item.id} className="overview-row">
        <span>{named && item.customer ? <strong>{item.customer}: </strong> : null}{item.text}{item.inventoryNote && ` ${item.inventoryNote}`}<span className="table-secondary-text">{until ? `Silenced until ${overviewDate(new Date(until).toISOString())}` : "Silenced until it changes"}</span></span>
        <button type="button" className="ui-button ui-button-outline ui-button-size-sm" disabled={!restore} onClick={() => restore?.(item.id)}>Show again</button>
      </li>
    })}</ul>
  </details>
}

export function OverviewAttention({ items, named, hideEmpty }: { items: AttentionItem[]; named?: boolean; hideEmpty?: boolean }) {
  const alerts = useSoftwareAlerts(items)
  const { silenced, silence, restore, loading, error } = useSilencedAlerts()
  if (hideEmpty && !alerts.length) return null
  if (loading) return <section id="attention" className="overview-panel" role="status">Checking for alerts…</section>
  const { shown, hidden } = splitSilenced(alerts, silenced)
  const upcoming = named ? [] : shown.filter(item => item.due)
  const current = named ? shown : shown.filter(item => !item.due)
  const Icon = error || current.some((item) => item.state === "error") ? CircleX : current.length ? CircleAlert : CircleCheck
  const showCurrent = Boolean(error || current.length || hidden.length || !upcoming.length)
  return <>
    {showCurrent && <section id="attention" className="overview-panel" aria-labelledby="attention-title" tabIndex={-1}>
      <div className="overview-panel-title">
        <Icon className={Icon === CircleX ? "state-icon is-error" : current.length ? "state-icon is-attention" : "state-icon is-ok"} aria-hidden="true" />
        <h2 id="attention-title">{error || current.length ? "Needs your attention" : hidden.length ? "No other alerts" : "Nothing needs your attention"}</h2>
      </div>
      {error && <p role="alert" className="field-error-text">{error}</p>}
      {current.length ? <AttentionRows items={current} named={named} silence={silence} /> : null}
      <SilencedRows items={hidden} named={named} silenced={silenced} restore={restore} />
    </section>}
    {upcoming.length > 0 && <section id={showCurrent ? undefined : "attention"} tabIndex={-1} className="overview-panel" aria-labelledby="upcoming-title">
      <div className="overview-panel-title"><h2 id="upcoming-title">Coming up</h2></div>
      <AttentionRows items={upcoming} named={named} silence={silence} />
    </section>}
  </>
}
