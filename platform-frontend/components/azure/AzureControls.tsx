"use client"

import { useEffect, useState } from "react"
import { Check, Copy } from "lucide-react"
import { Button } from "@/components/ui/button"

export function SubscriptionId({ id, name }: { id: string; name: string }) {
  const [feedback, setFeedback] = useState<"copied" | "failed" | null>(null)

  useEffect(() => {
    if (feedback !== "copied") return
    const timer = setTimeout(() => setFeedback(null), 2000)
    return () => clearTimeout(timer)
  }, [feedback])

  async function copy() {
    try {
      await navigator.clipboard.writeText(id)
      setFeedback("copied")
    } catch {
      setFeedback("failed")
    }
  }

  return <>
    <div className="azure-subscription-id">
      <code className="detail-mono">{id}</code>
      <Button type="button" variant="ghost" size="sm" onClick={copy} aria-label={`Copy subscription ID for ${name}`} title="Copy subscription ID">
        {feedback === "copied" ? <Check size={16} aria-hidden="true" /> : <Copy size={16} aria-hidden="true" />}
      </Button>
    </div>
    <span role="status" className={feedback === "failed" ? "field-error-text" : "sr-only"}>
      {feedback === "copied" ? "Subscription ID copied." : feedback === "failed" ? "Copy failed. Select and copy the ID manually." : ""}
    </span>
  </>
}
