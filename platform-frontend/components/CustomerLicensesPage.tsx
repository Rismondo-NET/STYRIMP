"use client"

import { useState } from "react"
import LicenseWorkbench, { type LicenseBasketDraft, type SubmitBasketResult } from "@/components/licenses/LicenseWorkbench"
import type {
  CustomerLicenseCapabilities,
  LicenseSubscriptionSummaryItem,
} from "@/types/customers"
import { submitLicenseRequests, type RequestNotice } from "@/lib/license-requests"
import type { MeResponse } from "@/types/modules"

type Props = {
  me: MeResponse
  moduleDisabled: boolean
  showPrices: boolean
  azureEnabled: boolean
  moduleDisabledMessage: React.ReactNode
  initialCapabilities: CustomerLicenseCapabilities | null
  initialSubscriptions: LicenseSubscriptionSummaryItem[]
  initialError: string | null
}

export default function CustomerLicensesPage({
  me,
  moduleDisabled,
  showPrices,
  azureEnabled,
  moduleDisabledMessage,
  initialCapabilities: capabilities,
  initialSubscriptions: subscriptions,
  initialError,
}: Props) {
  const [notice, setNotice] = useState<RequestNotice | null>(null)
  const [isSavingAction, setIsSavingAction] = useState(false)

  async function handleSubmitBasket(drafts: LicenseBasketDraft[]): Promise<SubmitBasketResult> {
    if (!me.customerId) {
      return { submittedDraftIds: [] }
    }

    setIsSavingAction(true)
    setNotice(null)

    const { submittedDraftIds, notice: result } = await submitLicenseRequests(`/api/v1/customers/${me.customerId}/licenses/actions`, drafts)
    setNotice(result.tone === "success" ? null : result)
    setIsSavingAction(false)
    return { submittedDraftIds }
  }

  return (
    <LicenseWorkbench
      audience="customer"
      tenantId={me.customer?.tenantId || me.homeTenantId || "Tenant not available"}
      commerceMode={capabilities?.commerceMode || "approval_required"}
      subscriptions={subscriptions}
      canManageActions={moduleDisabled ? false : (capabilities?.canManageActions ?? false)}
      key={`${me.userId}:${me.customer?.tenantId}`}
      userId={me.userId}
      azureHref={azureEnabled ? "/azure" : undefined}
      lastSyncAt={me.customer?.licensesLastSyncSuccessAt}
      isSubmitting={isSavingAction}
      catalogCustomerId={moduleDisabled ? null : me.customerId}
      priceCustomerId={showPrices ? me.customerId : null}
      notice={notice}
      error={initialError}
      onSubmitBasket={handleSubmitBasket}
      moduleDisabled={moduleDisabled}
      moduleDisabledMessage={moduleDisabledMessage}
    />
  )
}
