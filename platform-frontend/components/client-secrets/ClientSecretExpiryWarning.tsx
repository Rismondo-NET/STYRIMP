"use client"

import { usePathname } from "next/navigation"
import { useQuery } from "@tanstack/react-query"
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
  const { warnings, failed } = useSecretWarnings(!preview, initialStatus)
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

export function useSecretWarnings(enabled: boolean, initialStatus?: ClientSecretsResponse) {
  const { data, isError } = useQuery<ClientSecretsResponse>({
    queryKey: ["app-registrations"],
    enabled,
    staleTime: 30_000,
    refetchInterval: 5 * 60 * 1000,
    retry: false,
    queryFn: async ({ signal }) => {
      const response = await fetch("/api/v1/admin/client-secrets", { cache: "no-store", signal })
      if (!response.ok) throw new Error("Could not check client secret expiry.")
      return response.json()
    },
  })
  return { warnings: (enabled ? data : initialStatus)?.credentials.filter(secretProblem) ?? [], failed: enabled && isError }
}
