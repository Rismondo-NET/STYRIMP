"use client"

import { useEffect, useMemo, useRef, useState, useTransition, type FormEvent } from "react"
import { usePathname, useRouter, useSearchParams } from "next/navigation"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { InventoryBody } from "@/components/inventory/InventoryBody"
import { Table } from "@/components/ui/table"
import { formatDateTime, formatTime, parseDate } from "@/lib/datetime"
import { activityByDay, activityDate, activityHref, activityPath, areaLabel, results, visibleAreas, type ActivityItem, type ActivityPageData } from "@/lib/activity"
import { everyCustomer } from "@/lib/customer-selection"
import { pageSize } from "@/lib/inventory-table"
import type { NavigationInput } from "@/lib/navigation"
import styles from "./ActivityPage.module.css"

type Props = NavigationInput & {
  customersUnavailable?: boolean
  request?: typeof fetch
}

const filterKeys = ["actor", "search", "area", "result", "from", "to"]

export default function ActivityPage(props: Props) {
  const admin = props.variant === "admin"
  const router = useRouter()
  const pathname = usePathname()
  const params = useSearchParams()
  const [switching, startTransition] = useTransition()
  const [filtersOpen, setFiltersOpen] = useState(false)
  const [invalid, setInvalid] = useState("")
  const toggle = useRef<HTMLButtonElement>(null)
  const filters = new URLSearchParams()
  for (const key of filterKeys) {
    for (const value of params.getAll(key)) filters.append(key, value)
  }
  const canSeeSettings = admin && props.roles.includes("Partner.Admin")

  function navigate(form?: FormData) {
    setInvalid("")
    const next = new URLSearchParams()
    if (admin) next.set("customerId", props.customerId ?? everyCustomer)
    if (props.preview) {
      next.set("variant", props.variant)
      if (params.get("role")) next.set("role", params.get("role")!)
    }
    form?.forEach((value, key) => {
      const text = String(value).trim()
      if (text) next.set(key, text)
    })
    if (filtersOpen) {
      setFiltersOpen(false)
      toggle.current?.focus()
    }
    startTransition(() => router.push(next.size ? `${pathname}?${next}` : pathname, { scroll: false }))
  }

  function apply(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = new FormData(event.currentTarget)
    for (const key of ["from", "to"]) {
      const value = String(form.get(key)).trim()
      if (!value) continue
      const date = parseDate(value)
      if (!date) {
        setInvalid(key)
        event.currentTarget.querySelector<HTMLInputElement>(`[name="${key}"]`)?.focus()
        return
      }
      form.set(key, date)
    }
    if (form.get("from") && form.get("to") && String(form.get("from")) > String(form.get("to"))) {
      setInvalid("range")
      return
    }
    navigate(form)
  }

  return <div className="autopilot-devices-page">
    <header className="autopilot-page-header">
      <h1 className="page-heading">Activity</h1>
      <div className="activity-controls">
        {filters.size > 0 && <Button variant="ghost" onClick={() => navigate()}>Clear filters</Button>}
        <button ref={toggle} type="button" className="ui-button ui-button-outline ui-button-size-default activity-toggle" aria-controls="activity-filters"
          aria-expanded={filtersOpen} onClick={() => setFiltersOpen(!filtersOpen)}>
          Filters{filters.size ? ` (${filters.size})` : ""}
        </button>
      </div>
    </header>
    {props.customersUnavailable && <p className="notice-banner notice-banner-warning" role="status">
      The customer list could not be loaded. Reload the page to try again.
    </p>}
    <form key={filters.toString()} className="activity-filters" id="activity-filters" data-open={filtersOpen}
      aria-label="Filter activity" onSubmit={apply}>
      <label>
        <span className="field-label">Actor or target</span>
        <Input type="search" name="search" placeholder="Search name or target" maxLength={100} defaultValue={filters.get("search") ?? filters.get("actor") ?? ""} />
      </label>
      <label>
        <span className="field-label">Area</span>
        <select className="ui-input" name="area" defaultValue={filters.get("area") ?? ""}>
          <option value="">All areas</option>
          {visibleAreas(props)
            .map(([key, label]) => <option key={key} value={key}>{label}</option>)}
        </select>
      </label>
      <label>
        <span className="field-label">Result</span>
        <select className="ui-input" name="result" defaultValue={filters.get("result") ?? ""}>
          <option value="">All results</option>
          {Object.entries(results).filter(([key]) => key !== "prepared" || canSeeSettings)
            .map(([key, label]) => <option key={key} value={key}>{label}</option>)}
        </select>
      </label>
      {["from", "to"].map(key => <label key={key}>
        <span className="field-label">{key === "from" ? "From" : "Through"}</span>
        <Input type="text" name={key} placeholder="DD.MM.YYYY" defaultValue={activityDate(filters.get(key))}
          aria-invalid={invalid === key || (key === "to" && invalid === "range")} onChange={() => setInvalid("")} />
        {invalid === key && <span className="field-error-text" role="alert">Enter a valid date in DD.MM.YYYY.</span>}
        {key === "to" && invalid === "range" && <span className="field-error-text" role="alert">Choose an end date on or after the start.</span>}
      </label>)}
      <Button type="submit" disabled={switching}>Apply filters</Button>
    </form>
    {switching ? <p role="status">Loading activity...</p>
      : <History key={JSON.stringify([props.variant, props.customerId, props.roles, filters.toString()])}
          {...props} filters={filters.toString()} />}
  </div>
}

function History({ request = fetch, filters, ...input }: Props & { filters: string }) {
  const { variant, customerId } = input
  const every = variant === "admin" && !customerId
  const [items, setItems] = useState<ActivityItem[]>([])
  const rows = useMemo(() => activityByDay(items).flatMap(([day, events]) => [
    { id: "day-" + day, day, event: null },
    ...events.map(event => ({ id: event.id, day, event })),
  ]), [items])
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [pending, setPending] = useState<{ cursor: string | null; manual?: boolean } | null>({ cursor: null })
  const [error, setError] = useState("")
  const focusRow = useRef<string | null>(null)
  const end = useRef<HTMLDivElement>(null)
  const status = useRef<HTMLSpanElement>(null)

  useEffect(() => {
    if (!pending) return
    const controller = new AbortController()
    async function read(cursor: string | null) {
      try {
        const path = activityPath(variant, customerId, filters, cursor)
        const response = await request(path, { cache: "no-store", signal: controller.signal })
        if (!response.ok) {
          if (response.status === 400) throw new RangeError()
          if (response.status === 401 || response.status === 403) {
            if (!controller.signal.aborted) {
              setItems([])
              setNextCursor(null)
              setError("You no longer have access to this activity. Sign in again or contact your administrator.")
            }
            return
          }
          throw new Error()
        }
        const data: ActivityPageData = await response.json()
        if (controller.signal.aborted) return
        setError("")
        // The button can disappear. Keep focus here only if the user has stayed with it.
        if ((pending?.manual || !data.nextCursor) && end.current?.contains(document.activeElement)) {
          status.current?.focus({ preventScroll: true })
          focusRow.current = pending?.manual ? data.items[0]?.id ?? null : null
        }
        setItems((current) => cursor ? current.concat(data.items) : data.items)
        setNextCursor(data.nextCursor)
      } catch (problem) {
        if (!controller.signal.aborted) setError(problem instanceof RangeError
          ? "Check the activity filters and date range, or clear the filters and try again."
          : "Activity could not be loaded. Try again in a moment.")
      } finally {
        if (!controller.signal.aborted) setPending(null)
      }
    }
    void read(pending.cursor)
    return () => controller.abort()
  }, [customerId, filters, pending, request, variant])

  useEffect(() => {
    if (pending || error || !nextCursor || !("IntersectionObserver" in window)) return
    let active = true
    const observer = new IntersectionObserver(entries => {
      if (!active || !entries.some(entry => entry.isIntersecting)) return
      observer.disconnect()
      setPending(current => current ?? { cursor: nextCursor })
    }, { rootMargin: "0px 0px 320px" })
    observer.observe(end.current!)
    return () => { active = false; observer.disconnect() }
  }, [pending, error, nextCursor])

  function load() {
    setPending(current => current ?? { cursor: nextCursor, manual: true })
  }

  const count = `${items.length} ${items.length === 1 ? "event" : "events"} loaded`
  return <div className="autopilot-table-region">
    {items.length > 0 && <div className="activity-surface">
      <Table className="activity-table" aria-label="Activity, newest first" aria-busy={Boolean(pending)} aria-rowcount={nextCursor ? -1 : rows.length + 1}>
        <thead><tr aria-rowindex={1}>
          <th scope="col">Vienna time</th>
          <th scope="col">Actor</th>
          <th scope="col">What happened</th>
          {every && <th scope="col">Customer</th>}
          <th scope="col">Area</th>
          <th scope="col">Result</th>
        </tr></thead>
        <InventoryBody rows={rows} bounded={rows.length > pageSize} height={56} span={every ? 6 : 5}>
          {({ id, day, event: row }, index) => {
            if (!row) return <tr key={id} aria-rowindex={index + 2}>
              <th className={styles.day} scope="row" colSpan={every ? 6 : 5}>{day}</th>
            </tr>
            const href = activityHref(input, row)
            return <tr key={id} aria-rowindex={index + 2} className="activity-event" tabIndex={-1} ref={node => {
              if (node && focusRow.current === row.id) {
                focusRow.current = null
                if (document.activeElement === status.current) node.focus()
              }
            }}>
              <td><time dateTime={row.createdAt} title={formatDateTime(row.createdAt)}>{formatTime(row.createdAt)}
                <span className="sr-only"> on {day}, Vienna</span>
              </time></td>
              <td>{row.actor}</td>
              <td className="activity-description">
                {row.message}
                {row.target && <span className="table-secondary-text">{row.requestId && href
                  ? <a className="summary-link" href={href}>{row.target}</a> : row.target}</span>}
              </td>
              {every && <td className="activity-customer">{row.customerName ?? (row.customerId ? "Unknown customer" : "Partner console")}</td>}
              <td>{href && !row.requestId ? <a className="summary-link" href={href}>
                {areaLabel(input, row.area)}<span className="sr-only">{row.customerName ? ` for ${row.customerName}` : ""}. {row.message}</span>
              </a> : areaLabel(input, row.area)}</td>
              <td><Badge variant={row.result === "success" ? "success" : row.result === "failure" ? "destructive"
                : row.result === "requested" || row.result === "partial" || row.result === "prepared" ? "pending" : "neutral"}>{results[row.result]}</Badge></td>
            </tr>
          }}
        </InventoryBody>
      </Table>
    </div>}
    {error && !pending && <div className="notice-banner notice-banner-error" role="alert">{error}</div>}
    {!pending && !error && !items.length && <div className="empty-panel" role="status">
      <p className="empty-panel-title">{filters ? "No activity matches these filters" : "No activity yet"}</p>
      <p className="empty-panel-copy">{filters ? "Try a wider date range or clear the filters." : "Check back after someone makes a change."}</p>
    </div>}
    <div className="table-pagination-row" ref={end}>
      <span role="status" ref={status} tabIndex={-1} onBlur={() => { focusRow.current = null }}>{pending ? (items.length ? "Loading more activity..." : "Loading activity...") : items.length || !error ? count + (!nextCursor && !error ? " · End of results" : "") : ""}</span>
      {(error || nextCursor) && <Button className={!error && "IntersectionObserver" in window ? "activity-older" : undefined}
        variant="outline" aria-disabled={!!pending} onClick={load}>{error ? "Try again" : "Load older events"}</Button>}
    </div>
  </div>
}
