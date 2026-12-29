"use client"

import { useId, useState } from "react"
import SettingsNav from "@/components/SettingsNav"
import { buildLinks } from "@/lib/navigation"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { count, request, type Settings } from "@/lib/billing"

export function Country({ settings, value, onChange, optional = false }: {
  settings: Settings; value: string; onChange: (value: string) => void; optional?: boolean
}) {
  const id = useId()
  return <><label><span className="field-label">Country</span>
    <Input list={id} autoComplete="off" required={!optional} value={value}
      placeholder={optional ? `Default (${settings.market})` : "Search countries"}
      onChange={event => onChange(event.target.value)} />
  </label>
    <datalist id={id}>{Object.entries(settings.countries).map(([code, name]) =>
      <option key={code} value={code}>{name}</option>)}</datalist>
  </>
}

function Currency({ value, onChange }: {
  value: string; onChange: (value: string) => void
}) {
  const id = useId()
  return <><label><span className="field-label">Partner billing currency</span>
    <Input list={id} autoComplete="off" required value={value} pattern="[A-Z]{3}" maxLength={3}
      placeholder="EUR" onChange={e => onChange(e.target.value.toUpperCase())} />
  </label>
    <datalist id={id}>{["EUR", "GBP", "CHF", "SEK", "NOK", "DKK", "USD"].map(code => <option key={code}>{code}</option>)}</datalist>
  </>
}

export function marketCode(settings: Settings, text: string) {
  const value = text.trim().toUpperCase()
  if (Object.hasOwn(settings.countries, value)) return value
  const match = Object.keys(settings.countries).find(k => settings.countries[k].toUpperCase() === value)
  if (match) return match
  throw new Error("Choose a country from the list.")
}

type Impact = { customers: number; products: number }

export default function RegionSettings({ settings, preview }: { settings: Settings; preview?: Impact }) {
  const [defaults, setDefaults] = useState(settings)
  const [market, setMarket] = useState(defaults.market)
  const [currency, setCurrency] = useState(defaults.currency)
  const [impact, setImpact] = useState<Impact | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [saved, setSaved] = useState(false)
  function reset() { setError(""); setSaved(false); setImpact(null) }
  async function submit() {
    setBusy(true)
    setError("")
    try {
      const next = { market: marketCode(settings, market), currency }
      if (!impact) {
        setImpact(preview ?? await request<Impact>("/region/impact", next))
      } else {
        if (!preview) await request("/region", { ...next, ...impact })
        setDefaults({ ...defaults, ...next })
        setMarket(next.market)
        setSaved(true)
        setImpact(null)
      }
    } catch (e) { setError((e as Error).message); setImpact(null) }
    finally { setBusy(false) }
  }
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview: Boolean(preview) })
  return <section className="billing-page">
    <h1 className="page-heading">Region</h1>
    <SettingsNav active="region" preview={Boolean(preview)} />
    <p>The installation uses {settings.countries[defaults.market]} ({defaults.market}) and {defaults.currency}. Customers can have their own country. The partner billing currency applies to everyone.</p>
    <form className="billing-form" onSubmit={event => { event.preventDefault(); void submit() }}>
      <h2>Default price list</h2>
      <fieldset className="billing-row" disabled={busy}>
        <Country settings={defaults} value={market} onChange={v => { reset(); setMarket(v) }} />
        <Currency value={currency} onChange={v => { reset(); setCurrency(v) }} />
        <Button type="submit">{busy ? "Checking settings…" : impact ? "Save region" : "Review impact"}</Button>
      </fieldset>
      {impact && <p className="notice-banner notice-banner-warning" role="status">
        This change affects {count(impact.customers)} customers and {count(impact.products)} distinct products with prices in the current or proposed lists. Existing overrides stay in place.
      </p>}
      {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
      {saved && <p role="status">Region saved.</p>}
      <p className="billing-note">The customer’s country selects the price list. Choose the currency Microsoft bills your partner account in. STYRIMP does not convert currencies.</p>
      <p className="billing-row">
        <a className="summary-link" href={links.priceLists}>Upload price list</a>
        <a className="summary-link" href={links.markup}>Set markup and customer overrides</a>
      </p>
    </form>
    <p>Time zone · Europe/Vienna &nbsp; · &nbsp; Number and date format · German (Austria) &nbsp; · &nbsp; Prices · excl. VAT</p>
  </section>
}
