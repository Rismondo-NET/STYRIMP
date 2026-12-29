import type { AutopilotDevicesResponse, AutopilotUnavailableDeviceGroup } from "../types/autopilot"

export type AutopilotDataRequest = {
  customerId: string
  controller: AbortController
}

export class AutopilotDataRequests {
  private current: AutopilotDataRequest | null = null

  start(customerId: string): AutopilotDataRequest {
    this.cancel()
    const request = { customerId, controller: new AbortController() }
    this.current = request
    return request
  }

  isCurrent(request: AutopilotDataRequest): boolean {
    return this.current === request && !request.controller.signal.aborted
  }

  cancel(): void {
    this.current?.controller.abort()
    this.current = null
  }
}

export async function collectAutopilotDevicePages(
  readPage: (cursor: string | null) => Promise<AutopilotDevicesResponse>,
) {
  const devices = new Map<string, AutopilotDevicesResponse["items"][number]>()
  const unavailableGroups = new Map<string, AutopilotUnavailableDeviceGroup>()
  const seenCursors = new Set<string>()
  let cursor: string | null = null
  let totalCount = 0
  let deviceGroupCount = 0
  let message: string | null = null

  while (true) {
    const data = await readPage(cursor)
    for (const device of data.items) devices.set(device.id, device)
    for (const group of data.unavailableDeviceGroups || []) unavailableGroups.set(group.deviceGroupId, group)
    totalCount = data.totalCount
    deviceGroupCount = data.deviceGroupCount
    message = data.message || message

    if (!data.hasMore) break
    if (!data.nextCursor || seenCursors.has(data.nextCursor)) {
      throw new Error("The device list could not finish loading. Refresh devices to try again.")
    }
    seenCursors.add(data.nextCursor)
    cursor = data.nextCursor
  }

  return {
    items: [...devices.values()],
    totalCount,
    deviceGroupCount,
    message,
    unavailableDeviceGroups: [...unavailableGroups.values()],
  }
}
