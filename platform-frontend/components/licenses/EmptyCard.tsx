import type { ReactNode } from "react"
import { ListChecks } from "lucide-react"

export function EmptyCard({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div role="status" className="license-console-empty-card license-console-empty-card-with-icon">
      <span className="license-empty-state-icon" aria-hidden="true"><ListChecks /></span>
      <strong>{title}</strong>
      <span>{children}</span>
    </div>
  )
}
