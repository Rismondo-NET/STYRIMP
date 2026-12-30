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

export type AutopilotDeviceProgress = {
  items: AutopilotDevicesResponse["items"]
  totalCount: number
  message: string | null
  unavailableDeviceGroups: AutopilotUnavailableDeviceGroup[]
  cursors: string[]
}

export async function collectAutopilotDevicePages(
  readPage: (cursor: string | null) => Promise<AutopilotDevicesResponse>,
  { signal, publish, resume }: {
    signal?: AbortSignal
    publish?: (progress: AutopilotDeviceProgress) => void
    resume?: AutopilotDeviceProgress
  } = {},
) {
  const devices = new Map(resume?.items.map(device => [device.id, device]))
  const unavailableGroups = new Map(resume?.unavailableDeviceGroups.map(group => [group.deviceGroupId, group]))
  const seenCursors = new Set(resume?.cursors)
  let cursor = resume?.cursors.at(-1) ?? null
  let message = resume?.message ?? null

  while (true) {
    signal?.throwIfAborted()
    const data = await readPage(cursor)
    signal?.throwIfAborted()
    for (const device of data.items) devices.set(device.id, device)
    for (const group of data.unavailableDeviceGroups || []) unavailableGroups.set(group.deviceGroupId, group)
    message = data.message || message

    if (!data.hasMore && devices.size < data.totalCount) {
      throw new Error("Some devices are missing. Refresh devices to load the list again.")
    }
    if (!data.hasMore) return {
      items: [...devices.values()],
      totalCount: data.totalCount,
      deviceGroupCount: data.deviceGroupCount,
      message,
      unavailableDeviceGroups: [...unavailableGroups.values()],
    }
    if (!data.nextCursor || seenCursors.has(data.nextCursor)) {
      throw new Error("The device list could not finish loading. Refresh devices to try again.")
    }
    cursor = data.nextCursor
    seenCursors.add(cursor)
    // Keep an immutable checkpoint so a retry can continue at the failed page.
    publish?.({
      items: [...devices.values()], totalCount: data.totalCount, message,
      unavailableDeviceGroups: [...unavailableGroups.values()], cursors: [...seenCursors],
    })
  }
}
