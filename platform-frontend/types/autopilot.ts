export type AutopilotCapabilitiesResponse = {
  canReadDeviceGroups: boolean
  canReadDevices: boolean
  canUploadToExistingDeviceGroup: boolean
  canCreateDeviceGroup: boolean
  canRemoveDevices: boolean
  canMoveDevicesBetweenGroups: boolean
  canRenameDeviceGroup: boolean
  notes: string[]
}

export type AutopilotDeviceGroup = {
  deviceGroupId: string
  deviceGroupName: string
  createdAt: string | null
  deviceCount: number
  source: string
}

export type AutopilotRenameDeviceGroupPreflightResponse = {
  sourceDeviceGroupId: string
  sourceDeviceGroupName: string
  deviceCount: number
  canRename: boolean
  blockingMessage: string | null
}

export type AutopilotDeviceGroupsResponse = {
  totalCount: number
  items: AutopilotDeviceGroup[]
}

export type AutopilotDevice = {
  id: string
  serialNumber: string
  productKeyPresent: boolean
  hardwareHashPresent: boolean
  manufacturer: string | null
  model: string | null
  deviceGroupId: string
  deviceGroupName: string
  uploadedBy: string | null
  uploadedDate: string | null
  policyId: string | null
  profileId: string | null
  source: string
  snapshotSyncedAt?: string | null
}

export type AutopilotUnavailableDeviceGroup = {
  deviceGroupId: string
  deviceGroupName: string
  snapshotDeviceCount: number
  snapshotSyncedAt: string | null
}

export type OverviewDevices = Partial<Pick<AutopilotDevicesResponse, "deviceGroupCount" | "nextCursor">> & {
  items: Pick<AutopilotDevice, "serialNumber" | "deviceGroupId" | "deviceGroupName" | "manufacturer" | "model" |
    "hardwareHashPresent" | "productKeyPresent" | "uploadedDate" | "snapshotSyncedAt">[]
  totalCount: number
  syncedAt?: string | null
  /** False when the customer's automatic device sync is off. */
  automatic?: boolean
  hasMore?: boolean
  message?: string | null
  unavailableDeviceGroups?: AutopilotUnavailableDeviceGroup[]
}

export type AutopilotDevicesResponse = {
  deviceGroupCount: number
  totalCount: number
  items: AutopilotDevice[]
  nextCursor: string | null
  hasMore: boolean
  message: string | null
  unavailableDeviceGroups?: AutopilotUnavailableDeviceGroup[]
}

export type AutopilotTrackedWriteResponse = {
  operationId: string
  localBatchId: string | null
  deviceGroupId: string
  deviceGroupName: string
  requestedCount: number
  status: string
  providerStatusCode: number
  statusUrl: string | null
  requestId: string | null
  correlationId: string | null
  retryAfter: string | null
  message: string | null
}

export type DeleteAutopilotDeviceResult = {
  deviceId: string
  status: string
  message: string
}

export type DeleteAutopilotDevicesResponse = {
  operationId: string
  deviceGroupId: string
  deviceGroupName: string
  requestedCount: number
  succeededCount: number
  failedCount: number
  results: DeleteAutopilotDeviceResult[]
  notes: string[]
}

export type AutopilotDeviceGroupTransitionItem = {
  deviceId: string
  serialNumber: string | null
  sourceDeviceGroupId: string
  targetDeviceGroupId: string
  status: string
  userErrorReason: string
}

export type AutopilotDeviceGroupTransitionResponse = {
  operationId: string
  sourceDeviceGroupId: string
  sourceDeviceGroupName: string
  targetDeviceGroupId: string
  targetDeviceGroupName: string
  requestedCount: number
  succeededCount: number
  failedCount: number
  skippedCount: number
  sourceDeviceGroupRemoved: boolean
  sourceDeviceGroupEmpty: boolean
  targetContainsAllExpectedDevices: boolean
  results: AutopilotDeviceGroupTransitionItem[]
  notes: string[]
}

export type ApiErrorResponse = {
  message?: string
  error?: {
    code?: string
    message?: string
    details?: unknown
  }
}
