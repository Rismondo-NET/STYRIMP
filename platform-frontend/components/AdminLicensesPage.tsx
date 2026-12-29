"use client"

import { useEffect, useState, useTransition } from "react"
import { useRouter } from "next/navigation"
import { Button } from "@/components/ui/button"
import LicenseWorkbench, { type LicenseBasketDraft, type SubmitBasketResult } from "@/components/licenses/LicenseWorkbench"
import { MissingMarkup } from "@/components/licenses/MissingMarkup"
import { request as billingRequest, type Customer as BillingCustomer } from "@/lib/billing"
import { submitLicenseRequests, type RequestNotice } from "@/lib/license-requests"
import type { CustomerLicenseSubscriptionsSummary, CustomerListItem, LicenseSubscriptionSummaryItem } from "@/types/customers"
import type { MeResponse } from "@/types/modules"
import { ADMIN_PREFIX } from "@/lib/navigation"

type Props = {
  me: MeResponse
  customer: CustomerListItem
  subscriptions: LicenseSubscriptionSummaryItem[] | null
}

export default function AdminLicensesPage({ me, customer, subscriptions }: Props) {
  const router = useRouter()
  const [refreshing, startRefresh] = useTransition()
  const [syncing, setSyncing] = useState(false)
  const [submitting, setSubmitting] = useState(false)
  const [notice, setNotice] = useState<RequestNotice | null>(null)
  const [withoutMarkup, setWithoutMarkup] = useState(false)
  const busy = refreshing || syncing || submitting
  const base = `/api/v1/admin/customers/${encodeURIComponent(customer.id)}/licenses`

  useEffect(() => {
    let active = true
    billingRequest<BillingCustomer[]>("/customers").then(
      rows => { if (active) setWithoutMarkup(rows.some(row => row.id === customer.id && row.effectiveMarkup === null)) }, () => {})
    return () => { active = false }
  }, [customer.id])

  useEffect(() => {
    if (!notice || notice.tone === "error") return
    const timeout = window.setTimeout(() => setNotice(null), 4000)
    return () => window.clearTimeout(timeout)
  }, [notice])

  async function handleRunSync() {
    setSyncing(true)
    setNotice(null)
    const failure = "License data could not be synced from Partner Center. Please try again."
    try {
      const response = await fetch(`${base}/sync/run`, { method: "POST" })
      const data: (Partial<CustomerLicenseSubscriptionsSummary> & { message?: string }) | null = await response.json().catch(() => null)
      if (!response.ok) setNotice({ tone: "error", message: data?.message || failure })
      else if (data?.outcome === "superseded") setNotice({ tone: "info", message: "A newer sync finished first. Its result is shown." })
      else if (data?.outcome === "synced") setNotice({ tone: "success", message: "License subscriptions were synced from Partner Center." })
      else setNotice({ tone: "error", message: "The result of the sync could not be read. Check the last sync time before trying again." })
    } catch {
      setNotice({ tone: "error", message: failure })
    } finally {
      setSyncing(false)
      startRefresh(() => router.refresh())
    }
  }

  async function handleSubmitBasket(drafts: LicenseBasketDraft[]): Promise<SubmitBasketResult> {
    setSubmitting(true)
    setNotice(null)
    try {
      const { submittedDraftIds, notice: result } = await submitLicenseRequests(`${base}/actions`, drafts)
      if (result.tone !== "success") setNotice(result)
      return { submittedDraftIds }
    } finally {
      setSubmitting(false)
    }
  }

  return <LicenseWorkbench
    key={`${me.userId}:${customer.tenantId}`}
    audience="admin"
    tenantId={customer.tenantId}
    commerceMode={customer.licensesCommerceMode}
    syncEnabled={customer.licensesSyncEnabled}
    subscriptions={subscriptions ?? []}
    canManageActions={customer.status === "active"}
    userId={me.userId}
    azureHref={`${ADMIN_PREFIX}/azure?customerId=${encodeURIComponent(customer.id)}`}
    lastSyncAt={customer.licensesLastSyncSuccessAt}
    exportCustomerId={customer.id}
    isSubmitting={busy}
    catalogCustomerId={customer.id}
    priceCustomerId={customer.id}
    shopNotice={withoutMarkup ? <MissingMarkup href={`${ADMIN_PREFIX}/customer?customerId=${encodeURIComponent(customer.id)}`} /> : null}
    notice={notice}
    error={subscriptions ? null : "Could not load subscriptions right now."}
    headerActions={<Button type="button" variant="outline" onClick={() => void handleRunSync()} disabled={busy || customer.status !== "active"}>{syncing || refreshing ? "Syncing licenses..." : "Sync now"}</Button>}
    onSubmitBasket={handleSubmitBasket}
  />
}
