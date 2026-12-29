"use client"

import { usePathname } from "next/navigation"
import { useEffect, useState } from "react"
import { secretProblem } from "@/lib/client-secrets/presentation"
import { formatDate } from "@/lib/datetime"
import { CLIENT_SECRET_LABELS, type ClientSecretsResponse } from "@/types/client-secrets"
import { ADMIN_PREFIX } from "@/lib/navigation"

export default function ClientSecretExpiryWarning({ initialStatus, preview = false }: { initialStatus?: ClientSecretsResponse; preview?: boolean }) {
  const path = usePathname()
  if (path === "/preview/client-secrets" || path === `${ADMIN_PREFIX}/settings/client-secrets`) return null
  return <ExpiryWarning initialStatus={initialStatus} preview={preview} />
}

function ExpiryWarning({ initialStatus, preview }: { initialStatus?: ClientSecretsResponse; preview: boolean }) {
  const [status, setStatus] = useState<ClientSecretsResponse | null>(initialStatus ?? null)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    if (preview) return
    const controller = new AbortController()
    async function loadStatus() {
      try {
        const response = await fetch("/api/v1/admin/client-secrets", { cache: "no-store", signal: controller.signal })
        if (!response.ok) throw new Error("Could not check client secret expiry.")
        setStatus(await response.json())
        setFailed(false)
      } catch {
        if (!controller.signal.aborted) setFailed(true)
      }
    }
    void loadStatus()
    const interval = window.setInterval(() => void loadStatus(), 5 * 60 * 1000)
    return () => {
      controller.abort()
      window.clearInterval(interval)
    }
  }, [preview])

  const warnings = status?.credentials.filter(secretProblem) ?? []
  if (!failed && warnings.length === 0) return null

  return (
    <div className="notice-banner notice-banner-warning" role="status">
      <div>{failed ? <p className="notice-message">Client secret expiry could not be checked. Open Settings to check the credential status.</p> : warnings.map((credential) => (
        <p className="notice-message" key={credential.key}>
          {CLIENT_SECRET_LABELS[credential.key]} client secret {secretProblem(credential)}.
          {credential.expiresAt ? ` Expiry date ${formatDate(credential.expiresAt)}.` : ""}
        </p>
      ))}</div>
      <a className="summary-link" href={`${ADMIN_PREFIX}/settings/client-secrets`}>Review client secrets</a>
    </div>
  )
}
