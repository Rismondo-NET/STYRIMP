import { useLayoutEffect, useRef, useState, type ReactNode } from "react"
import { flushSync } from "react-dom"
import { pageSize } from "@/lib/inventory-table"

type Range = { start: number; end: number; before: number; after: number }

// Keep native table layout and document scrolling. Each gap stands in for a run
// of unmounted rows. A focused control and its Tab neighbours stay mounted even
// when the user scrolls away or opens a modal.
export function InventoryBody<T extends { id: string }>({ rows, height, span, bounded, children }: {
  rows: T[]; bounded: boolean; height: number; span: number; children: (row: T, index: number) => ReactNode
}) {
  const body = useRef<HTMLTableSectionElement>(null)
  const jump = useRef<{ index: number; y: number; edge: "bottom" | "top" } | null>(null)
  const heights = useRef(new Map<string, number>())
  const [focus, setFocus] = useState<string>()
  const pinned = focus === undefined ? -1 : rows.findIndex(row => row.id === focus)
  const [printing, setPrinting] = useState(false)
  const [ranges, setRanges] = useState<Range[]>([])

  useLayoutEffect(() => {
    if (!bounded) return
    const before = () => flushSync(() => setPrinting(true))
    const after = () => setPrinting(false)
    window.addEventListener("beforeprint", before)
    window.addEventListener("afterprint", after)
    return () => {
      window.removeEventListener("beforeprint", before)
      window.removeEventListener("afterprint", after)
    }
  }, [bounded])

  useLayoutEffect(() => {
    if (!bounded || printing) return
    const node = body.current!
    const sizes = heights.current
    // When jumping into a spacer there is no visible row for native scroll
    // anchoring. Keep the target in place as wrapped rows replace estimates.
    const anchor = jump.current
    jump.current = null
    if (anchor) {
      const row = node.querySelector(`tr[aria-rowindex="${anchor.index + 2}"]`)
      if (row) window.scrollBy(0, row.getBoundingClientRect()[anchor.edge] - anchor.y)
    }
    function update() {
      const top = -node.getBoundingClientRect().top
      const bottom = top + window.innerHeight
      const offsets = [0]
      for (const row of rows) offsets.push(offsets.at(-1)! + (sizes.get(row.id) ?? height))
      let start = 0
      while (start < rows.length - 1 && offsets[start + 1] < top - 480) start++
      let end = start + 1
      while (end < rows.length && offsets[end] < bottom + 480) end++
      const last = rows.length - 1
      if (bottom >= offsets[rows.length] && ranges.at(-1)?.after) {
        jump.current = { index: last, edge: "bottom", y: offsets[rows.length] - top }
      } else if (top > 0 && top < offsets[rows.length]) {
        let index = start
        while (index < last && offsets[index + 1] <= top) index++
        if (!ranges.some(range => index >= range.start && index < range.end))
          jump.current = { index, edge: "top", y: offsets[index] - top }
      }
      const blocks = [{ start, end }]
      if (pinned >= 0) {
        const left = Math.max(0, pinned - 1)
        const right = Math.min(rows.length, pinned + 2)
        if (right < start) blocks.unshift({ start: left, end: right })
        else if (left > end) blocks.push({ start: left, end: right })
        else blocks[0] = { start: Math.min(start, left), end: Math.max(end, right) }
      }
      const next = blocks.map(({ start, end }, i) => ({
        start, end, before: offsets[start] - offsets[blocks[i - 1]?.end ?? 0],
        after: i === blocks.length - 1 ? offsets[rows.length] - offsets[end] : 0,
      }))
      setRanges(current => JSON.stringify(current) === JSON.stringify(next) ? current : next)
    }
    const mounted = node.querySelectorAll("tr[aria-rowindex]")
    function measure() {
      for (const row of mounted) {
        const index = Number(row.getAttribute("aria-rowindex")) - 2
        sizes.set(rows[index].id, row.getBoundingClientRect().height)
      }
      update()
    }
    const observer = new ResizeObserver(measure)
    for (const row of mounted) observer.observe(row)
    measure()
    window.addEventListener("scroll", update)
    window.addEventListener("resize", update)
    return () => {
      observer.disconnect()
      window.removeEventListener("scroll", update)
      window.removeEventListener("resize", update)
    }
  }, [bounded, printing, rows, height, pinned, ranges])

  const blocks = !bounded || printing ? [{ start: 0, end: rows.length, before: 0, after: 0 }]
    : ranges.length ? ranges : [{ start: 0, end: pageSize, before: 0, after: 0 }]
  const gap = (size: number, key: string) => size > 0 && <tr key={key} aria-hidden="true">
    <td colSpan={span} style={{ height: size, border: 0, padding: 0 }} />
  </tr>
  const mounted = blocks.flatMap(({ start, end, before, after }, i) => [
    gap(before, "before-" + i),
    ...rows.slice(start, end).map((row, index) => children(row, start + index)),
    gap(after, "after"),
  ])
  // A sort can move focus outside the old ranges before the layout effect recalculates them.
  if (pinned >= 0 && !blocks.some(range => pinned >= range.start && pinned < range.end))
    mounted.push(children(rows[pinned], pinned))
  return <tbody ref={body} onFocusCapture={event => {
    setFocus(rows[Number(event.target.closest("tr")?.getAttribute("aria-rowindex")) - 2]?.id)
  }}>{mounted}</tbody>
}
