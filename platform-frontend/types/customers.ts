import type { SeatEvidence } from "../lib/assigned-seats"
export type CustomerListItem = {
  id: string
  name: string
  tenantId: string
  emailDomain?: string
  status: string
  userCount: number
  allowedModules: string[]
  autopilotPartnerCenterSyncEnabled: boolean
  autopilotPartnerCenterLastSyncedAt?: string
  autopilotPartnerCenterLastFailedAt?: string
  autopilotPartnerCenterDeviceCount: number
  autopilotPartnerCenterSyncEligibleDeviceCount: number
  licensesSyncEnabled: boolean
  licensesLastSyncAttemptAt?: string
  licensesLastSyncSuccessAt?: string
  licensesLastSyncStatus?: string
  licensesLastSyncError?: string
  licensesCommerceMode: string
  /** Staff labels. Only the partner customer list carries them, and only for partner administrators. */
  tags?: string[]
}

export type CustomerSummary = {
  id: string
  name: string
  tenantId: string
  emailDomain?: string
  status: string
  allowedModules: string[]
  disabledModules?: string[]
  autopilotPartnerCenterSyncEnabled: boolean
  autopilotPartnerCenterLastSyncedAt?: string
  autopilotPartnerCenterLastFailedAt?: string
  autopilotPartnerCenterDeviceCount: number
  autopilotPartnerCenterSyncEligibleDeviceCount: number
  licensesSyncEnabled: boolean
  licensesLastSyncAttemptAt?: string
  licensesLastSyncSuccessAt?: string
  licensesLastSyncStatus?: string
  licensesLastSyncError?: string
  licensesCommerceMode: string
}

export type CustomerProvisionedUser = {
  accountSource?: "guest" | "customer" | null
  guestSuspended?: boolean | null
  approvalStatus?: string | null
  userId: string
  entraOid: string
  displayName: string
  email: string
  hasContactEmail: boolean
  requestUpdatesEnabled: boolean
  role: string
}

export type CustomerDetail = {
  customer: CustomerSummary
  tags?: string[]
  users: CustomerProvisionedUser[]
}

export type CustomerAutopilotPartnerCenterSyncResult = {
  customerId: string
  trigger: string
  deviceGroupCount: number
  syncedDeviceCount: number
  removedDeviceCount: number
  syncEligibleDeviceCount: number
  completedAt: string
}

export type CustomerLicenseCapabilities = {
  canManageActions: boolean
  providerWritesEnabled: boolean
  commerceMode: string
  message: string
}

export type CustomerLicenseSubscriptionsSummary = {
  outcome: "synced" | "disabled" | "superseded"
  totalSubscriptions: number
  azurePlanCount: number
  lastSeenAt?: string | null
}

export type LicenseSubscriptionSummaryItem = {
  id: string
  partnerCenterSubscriptionId: string
  friendlyName?: string | null
  skuPartNumber?: string | null
  offerId?: string | null
  quantity?: number | null
  status?: string | null
  termDuration?: string | null
  billingCycle?: string | null
  autoRenewEnabled?: boolean | null
  termEnd?: string | null
  noEndDate?: boolean
  cancellationAllowedUntilDate?: string | null
  isAzurePlan: boolean
  isUsageBased?: boolean
  /** The stored read of what happens at the end of the term. Partner administrators only. */
  endOfTerm?: { state: string; quantity?: number; readAt?: string; failedAt?: string; attemptedAt?: string; expiresAt?: string; termDay?: string }
  /** Whether a request can be placed for the next renewal. The reason is a plain sentence for when it cannot. */
  renewalPlan?: { syncedAt?: string | null; seatsLastMonth: number | null; openRequestId: string | null; stale: boolean; unavailableReason: string | null }
  renewalRequest?: { possible: boolean; cancellationPossible?: boolean; date: string | null; reason: string | null }
  lastSeenAt: string
}

export type RenewalState = "waiting" | "approved" | "due_soon" | "due" | "needs_review" | "unconfirmed" | "completed" | "closed"
export type RenewalRequestSummary = { confirmCancellation?: boolean; date: string; seats: number; state: RenewalState; reviewReason: string | null }

export type LicenseCommerceActionSummary = {
  /** Seat reductions on partner console routes only. */
  seatEvidence?: SeatEvidence
  alreadyVisible?: { observed: string; readAt: string }
  confirmedByMicrosoft?: boolean
  verification?: {
    state: "confirmed" | "pending" | "differs" | "uncheckable"
    readAt?: string | null
    expectedTotal?: number | null
    observed?: string | null
    reason?: string | null
    waitingForSync?: boolean
    matchesAtLastCheck?: boolean
    checksAgain?: boolean
  }
  offerChecked?: boolean | null
  id: string
  customerId: string
  partnerCenterSubscriptionId?: string | null
  actionType: string
  status: string
  requestedQuantity?: number | null
  requestedSeatDelta?: number | null
  targetOfferId?: string | null
  targetSkuId?: string | null
  productTitle?: string | null
  termDuration?: string | null
  billingPlan?: string | null
  targetAzureSubscriptionName?: string | null
  confirmationNote?: string | null
  failureReason?: string | null
  azureSubscription?: boolean
  decidedAt?: string | null
  decidedByDisplayName?: string | null
  decisionNote?: string | null
  canCancel?: boolean
  canReopen?: boolean
  canReportIncomplete?: boolean
  couldNotComplete?: boolean
  reopened?: boolean
  expectedTotal?: number
  canDecide?: boolean
  canComplete?: boolean
  canDelete?: boolean
  /** Set when the request is for the next renewal of the subscription. The status is renewal_pending or renewal_approved while it is open. */
  renewal?: RenewalRequestSummary | null
  providerWriteAttempted: boolean
  createdByDisplayName?: string | null
  createdByEmail?: string | null
  createdAt: string
  updatedAt: string
  executedAt?: string | null
}
