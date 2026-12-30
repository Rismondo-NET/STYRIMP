export type ModuleManifestItem = {
  key: string
  title: string
  description: string
  href: string
  enabled: boolean
  comingSoon: boolean
  summary: {
    label: string
    value: number | null
  }
}

export type MeResponse = {
  staffAppConfirmBy?: string | null
  userId: string
  customerId: string | null
  oid: string
  homeTenantId: string
  displayName: string
  email: string | null
  roles: string[]
  /** The right to request changes, given per person by a partner administrator. */
  mayRequestChanges?: boolean
  customer?: {
    id: string
    name: string
    tenantId: string
    status: string
    disabledModules?: string[]
    licensesSyncEnabled: boolean
    licensesLastSyncAttemptAt?: string | null
    licensesLastSyncSuccessAt?: string | null
    licensesLastSyncStatus?: string | null
    licensesLastSyncError?: string | null
    licensesCommerceMode: string
  } | null
}
