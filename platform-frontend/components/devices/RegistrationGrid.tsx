import { useLayoutEffect, useRef, useState } from "react"
import { CheckCircle2, Trash2 } from "lucide-react"
import { Button } from "@/components/ui/button"
import { fields, labels, type Row, type Field, type validate } from "@/lib/registration"
import styles from "./registration.module.css"

type Props = {
  rows: Row[]
  checks: ReturnType<typeof validate>
  focus: { index: number; field?: Field } | null
  change: (index: number, field: Field, value: string) => void
  remove: (index: number) => void
  advance: (index: number) => void
  paste: (text: string, index: number, column: number) => void
}

export function RegistrationGrid({ rows, checks, focus, change, remove, advance, paste }: Props) {
  const panel = useRef<HTMLDivElement>(null)
  const [viewport, setViewport] = useState({ top: 0, height: 400, narrow: false })
  const [active, setActive] = useState(-1)
  useLayoutEffect(() => {
    const node = panel.current!
    const update = () => setViewport({ top: node.scrollTop, height: node.clientHeight, narrow: node.clientWidth < 740 })
    const observer = new ResizeObserver(update)
    observer.observe(node)
    update()
    node.addEventListener("scroll", update)
    return () => { observer.disconnect(); node.removeEventListener("scroll", update) }
  }, [])

  // Keep the active row and its Tab neighbours mounted even during a scrollbar jump.
  const visible = []
  let height = 0, previous = ""
  const { narrow, top } = viewport
  for (const [index, row] of rows.entries()) {
    const keys = fields(row)
    const header = !narrow && previous !== keys.join()
    previous = keys.join()
    const size = narrow ? 54 + keys.length * 72 : 60 + (header ? 34 : 0) + (keys.length > 3 ? 74 : 0)
    if ((height + size >= top - 300 && height <= top + viewport.height + 300) ||
      Math.abs(index - active) <= 1 || focus?.index === index)
      visible.push({ row, index, keys, header, offset: height })
    height += size
  }

  useLayoutEffect(() => {
    if (!focus) return
    const node = panel.current?.querySelector<HTMLTextAreaElement>(`[data-index="${focus.index}"] textarea${focus.field ? '[data-field="' + focus.field + '"]' : ''}`)
    node?.focus({ preventScroll: true })
    node?.scrollIntoView({ block: "nearest" })
    node?.select()
  }, [focus])

  return <div ref={panel} className={styles.grid} data-narrow={narrow} aria-label="Device rows" role="group">
    <div style={{ height }}>
      {visible.map(({ row, index, keys, header, offset }) => {
        const check = checks[index]
        const number = index + 1
        const columns = keys.length === 1 ? styles.single : styles.multiple
        return <div key={row.id} data-index={index} className={styles.entry} style={{ top: offset }} onFocus={() => setActive(index)}>
          {header && <div className={styles.head + " " + columns} aria-hidden="true">
            <span>#</span><div>{keys.slice(0, 3).map(key => <span key={key}>{labels[key]}</span>)}</div><span>Status</span>
          </div>}
          <div className={styles.row + " " + columns}>
            <span>{narrow && "Device "}{number}</span>
            <div className={styles.cells}>
              {keys.map((field, column) => <label key={field}>
                {(narrow || column >= 3) && labels[field]}
                <textarea className="ui-input" rows={1} value={row[field]} spellCheck={false} autoComplete="off"
                  data-field={field} aria-label={labels[field] + " " + number}
                  aria-invalid={Boolean(check?.message && check.field === field)}
                  onChange={event => change(index, field, event.target.value)}
                  onKeyDown={event => {
                    if (event.key === "Enter" && !event.nativeEvent.isComposing) { event.preventDefault(); advance(index) }
                  }}
                  onPaste={event => {
                    const text = event.clipboardData.getData("text/plain")
                    if (/[\t\r\n]/.test(text)) { event.preventDefault(); paste(text, index, column) }
                  }} />
              </label>)}
            </div>
            {check?.message ? <button type="button" className={styles.issue} title={check.message}
              onClick={event => event.currentTarget.parentElement?.querySelector<HTMLElement>(`[data-field="${check.field}"]`)?.focus()}>
              {check.message}
            </button> : check ? <span className={styles.complete}><CheckCircle2 size={16} />Complete</span> : <span>Empty</span>}
            <Button size="sm" variant="ghost" aria-label={"Delete row " + number} onClick={() => remove(index)}><Trash2 /></Button>
          </div>
        </div>
      })}
    </div>
  </div>
}
