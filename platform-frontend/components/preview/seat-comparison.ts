import type { Change, Count } from "@/lib/seat-comparison"
import type { PreviewComparison } from "../licenses/SeatComparison"

export function seatPreview(state: string | null): PreviewComparison {
  const months = state === "empty" ? [] : state === "first" ? ["2026-04"] : ["2026-02", "2026-03", "2026-04"]
  function read(month?: string) {
    if (!month) return null
    const day = month === "2026-04" ? "20" : month === "2026-03" ? "25" : "28"
    return { month, readAt: month + "-" + day + "T11:30:00Z", soFar: day === "20", early: day === "25" }
  }
  function count(value?: number | null): Count {
    if (value === undefined) return { state: "absent", quantity: 0 }
    return { state: value === null ? "unknown" : "present", quantity: value }
  }
  return (from = months.at(-2), to = months.at(-1)) => {
    function row(name: string, skuKey: string | null, values: (number | null | undefined)[]): Change {
      const before = count(values[months.indexOf(from!)])
      const after = count(values[months.indexOf(to!)])
      return { name, skuKey, before, after, delta: before.quantity == null || after.quantity == null ? null : after.quantity - before.quantity }
    }
    const rows = [
      row("Design Studio", "STUDIO:0002", [12, 16, 20]),
      row("Field Notes", "NOTES:0001", [10, 8, 6]),
      row("Project Desk", "DESK:0003", [undefined, undefined, 5]),
      row("Research Library", "LIBRARY:0001", [14, 14, 14]),
      row("Team Calendar", "CALENDAR:0002", [4, 4, state === "unknown" ? null : undefined]),
    ]
    if (state === "unknown" && to === "2026-04") rows.push(row("Planning Board", "BOARD:0001", [3, 5, null]), row("Unknown product", null, [null, null, null]))
    return { months, before: read(from), after: read(to), rows: months.length > 1 ? rows : [] }
  }
}
