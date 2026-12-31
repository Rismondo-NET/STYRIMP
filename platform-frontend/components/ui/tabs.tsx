import type { ReactNode } from "react"

type Tab<K extends string> = { key: K; label: ReactNode }

/**
 * The page tabs. The page renders the panel of the active tab as `${id}-panel-${key}`. Each other tab gets
 * an empty hidden panel here, so every aria-controls names an element that exists.
 */
export function Tabs<K extends string>({ id, label, tabs, active, onChange }: {
  id: string; label: string; tabs: readonly Tab<K>[]; active: K; onChange: (key: K) => void
}) {
  return <>
    <div className="autopilot-workspace-tabs" role="tablist" aria-label={label} onKeyDown={(event) => {
      if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return
      event.preventDefault()
      const index = tabs.findIndex(tab => tab.key === active)
      const next = event.key === "Home" ? 0 : event.key === "End" ? tabs.length - 1 :
        (index + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length
      onChange(tabs[next].key)
      document.getElementById(`${id}-tab-${tabs[next].key}`)?.focus()
    }}>
      {tabs.map(tab => <button key={tab.key} type="button" id={`${id}-tab-${tab.key}`} role="tab" aria-controls={`${id}-panel-${tab.key}`}
        aria-selected={tab.key === active} tabIndex={tab.key === active ? 0 : -1} className={tab.key === active ? "is-active" : ""}
        onClick={() => onChange(tab.key)}>{tab.label}</button>)}
    </div>
    {tabs.filter(tab => tab.key !== active).map(tab =>
      <div key={tab.key} id={`${id}-panel-${tab.key}`} role="tabpanel" aria-labelledby={`${id}-tab-${tab.key}`} hidden />)}
  </>
}
