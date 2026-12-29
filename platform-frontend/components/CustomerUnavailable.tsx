"use client"

import { useTransition } from "react"
import { useRouter } from "next/navigation"
import { Button } from "@/components/ui/button"
import type { CustomerProblem } from "@/lib/customer-selection"
import { ADMIN_PREFIX } from "@/lib/navigation"

const copy: Record<CustomerProblem, { title: string; text: string }> = {
  failed: { title: "Customers could not be loaded", text: "Nothing was changed. Try again in a moment." },
  empty: { title: "No customers yet", text: "Ask a partner admin to add the first customer tenant." },
  unknown: { title: "This customer is not available", text: "It may have been removed, or the link is wrong. Choose another customer in the top bar." },
}

/** Shown in place of a partner page that has no customer to work on. */
export default function CustomerUnavailable({ problem, canAdd }: { problem: CustomerProblem; canAdd: boolean }) {
  const router = useRouter()
  const [isPending, startTransition] = useTransition()
  const { title, text } = copy[problem]

  return <div className="empty-panel">
    <p className="empty-panel-title">{title}</p>
    <p className="empty-panel-copy">{problem === "empty" && canAdd ? "Open Customers to add the first customer tenant." : text}</p>
    {problem === "failed" ? <Button variant="outline" disabled={isPending} onClick={() => startTransition(() => router.refresh())}>{isPending ? "Loading customers..." : "Try again"}</Button> : null}
    {problem === "empty" && canAdd ? <p><a className="summary-link" href={`${ADMIN_PREFIX}/customers`}>Open Customers</a></p> : null}
  </div>
}
