import { useEffect, useState } from "react"
import { formatDateTime } from "@/lib/datetime"
import { change, spokenChange, seats, totals, type Comparison } from "@/lib/seat-comparison"
import { Button } from "@/components/ui/button"
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow, TableWrap } from "@/components/ui/table"
import { EmptyCard } from "./EmptyCard"
import styles from "./SeatComparison.module.css"

export type PreviewComparison = (from?: string, to?: string) => Comparison

function monthName(month: string) {
  return new Date(month + "-01T00:00:00Z").toLocaleString("en-GB", { month: "long", year: "numeric", timeZone: "UTC" })
}

function Delta({ value }: { value: number | null }) {
  if (!value) return change(value)
  return <><span aria-hidden="true">{change(value)}</span><span className="sr-only">{spokenChange(value)}</span></>
}

export function SeatComparison({ base, preview, admin }: { base: string | null; preview?: PreviewComparison; admin: boolean }) {
  const [pair, setPair] = useState<{ from: string; to: string }>()
  const [attempt, retry] = useState(0)
  const [result, setResult] = useState<{ data?: Comparison; failed?: boolean; attempt: number; pair?: typeof pair }>()
  useEffect(() => {
    const controller = new AbortController()
    async function read() {
      if (preview) return preview(pair?.from, pair?.to)
      const query = pair ? "?" + new URLSearchParams(pair) : ""
      const response = await fetch(base + "/seat-comparison" + query, { cache: "no-store", signal: controller.signal })
      if (!response.ok) throw new Error()
      return await response.json() as Comparison
    }
    void read().then(data => {
      if (!controller.signal.aborted) setResult({ data, pair, attempt })
    }).catch(() => {
      if (!controller.signal.aborted) setResult({ failed: true, pair, attempt })
    })
    return () => controller.abort()
  }, [base, preview, pair, attempt])

  const data = result?.data
  const loading = result?.attempt !== attempt || result.pair !== pair
  if (!loading && result?.failed) return <p role="alert">Could not load seat history. <Button variant="outline" onClick={() => { setPair(undefined); retry(n => n + 1) }}>Retry</Button></p>
  if (!data) return <p role="status">Loading seat history…</p>
  const { months, before, after, rows } = data
  const from = pair?.from ?? before?.month ?? ""
  const to = pair?.to ?? after?.month ?? ""
  const sum = totals(rows)
  return <section className={styles.history} aria-label="Monthly seat comparison">
    <h2>Active seats by product</h2>
    {data.note && <p role="alert">{data.note}</p>}
    {!after ? <EmptyCard title="No seat history yet">The first successful subscription sync will save a reading. Compare seats after a sync in a second month.</EmptyCard>
      : !before ? <EmptyCard title="One month recorded">{monthName(after.month)}{after.soFar && " so far"} · Read {formatDateTime(after.readAt)}. {after.early && "This reading was more than 3 days before month end."} A sync in another month will make comparison available.</EmptyCard>
      : <>
        <div className={styles.selectors}>
          {([before, after] as const).map((read, i) => <div key={i}>
            <label>{i ? "After" : "Before"}
              <select className="ui-input" value={i ? to : from} onChange={event => setPair(i ? { from, to: event.target.value } : { from: event.target.value, to })}>
                {months.map(month => <option key={month} disabled={i ? month <= from : month >= to} value={month}>{monthName(month)}</option>)}
              </select>
            </label>
            {!loading && <p>Read {formatDateTime(read.readAt)}{read.soFar && " · Month so far"}
              {read.early && <strong>More than 3 days before month end</strong>}</p>}
          </div>)}
        </div>
        {loading ? <p role="status">Loading seat changes…</p>
          : !rows.length ? <EmptyCard title="No active seats in either month">Choose another pair of months to check other readings.</EmptyCard>
          : <>
            <p role="status">{sum.unknown ? `Totals unavailable. ${sum.unknown} ${sum.unknown === 1 ? "row has" : "rows have"} unknown seats.`
              : <>Total seats · {sum.before?.toLocaleString("de-AT")} before · {sum.after?.toLocaleString("de-AT")} after · <Delta value={sum.delta ?? null} /></>}</p>
            <TableWrap><Table aria-label="Active seats by product">
              <TableHeader><TableRow>{["Product", "Before", "After", "Change"].map(name => <TableHead scope="col" key={name}>{name}</TableHead>)}</TableRow></TableHeader>
              <TableBody>{rows.map((row, i) => <TableRow key={row.skuKey ?? i}>
                <TableCell>{row.name}{admin && row.skuKey && <small>{row.skuKey}</small>}</TableCell>
                <TableCell data-label="Before">{seats(row.before)}</TableCell>
                <TableCell data-label="After">{seats(row.after)}</TableCell>
                <TableCell data-label="Change"><Delta value={row.delta} /></TableCell>
              </TableRow>)}</TableBody>
            </Table></TableWrap>
          </>}
      </>}
  </section>
}
