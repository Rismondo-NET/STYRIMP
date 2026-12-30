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
  received: number
}

type ReadPage = (cursor: string | null) => Promise<AutopilotDevicesResponse>
type Publish = (progress: AutopilotDeviceProgress) => void

export async function collectAutopilotDevicePages(
  readPage: ReadPage, { signal, publish }: { signal?: AbortSignal; publish?: Publish } = {},
) {
  try {
    return await readList(readPage, signal, publish)
  } catch (error) {
    if (!(error instanceof Error && "code" in error && error.code === "DEVICE_LIST_EXPIRED")) throw error
    // Keep the partial rows on screen until the replacement read succeeds. Restart only once.
    return readList(readPage, signal)
  }
}

async function readList(readPage: ReadPage, signal?: AbortSignal, publish?: Publish) {
  const devices = new Map<string, AutopilotDevicesResponse["items"][number]>()
  const unavailableGroups = new Map<string, AutopilotUnavailableDeviceGroup>()
  const seenCursors = new Set<string>()
  let cursor: string | null = null
  let message: string | null = null
  let received = 0

  while (true) {
    signal?.throwIfAborted()
    const data = await readPage(cursor)
    signal?.throwIfAborted()
    // Partner Center counts rows. A device can appear in more than one group.
    received += data.items.length
    for (const device of data.items) devices.set(device.id, device)
    for (const group of data.unavailableDeviceGroups || []) unavailableGroups.set(group.deviceGroupId, group)
    message = data.message || message

    if (!data.hasMore && received < data.totalCount) {
      throw new Error("Some devices are missing. Refresh devices to load the list again.")
    }
    if (!data.hasMore) return {
      items: [...devices.values()],
      totalCount: devices.size,
      deviceGroupCount: data.deviceGroupCount,
      message,
      unavailableDeviceGroups: [...unavailableGroups.values()],
    }
    if (!data.nextCursor || seenCursors.has(data.nextCursor)) {
      throw new Error("The device list could not finish loading. Refresh devices to try again.")
    }
    cursor = data.nextCursor
    seenCursors.add(cursor)
    publish?.({
      items: [...devices.values()], totalCount: data.totalCount, message,
      unavailableDeviceGroups: [...unavailableGroups.values()], received,
    })
  }
}
