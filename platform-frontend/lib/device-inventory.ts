import type { AutopilotDevice } from "../types/autopilot"

type DeviceFilters = {
  search: string
  deviceGroupId: string
  manufacturer: string
  model: string
}

export type DeviceViewTab = "all" | "assigned" | "identity" | "oem"

export const EMPTY_FILTERS: DeviceFilters = {
  search: "",
  deviceGroupId: "",
  manufacturer: "",
  model: "",
}

function normalizeText(value: string | null | undefined) {
  return (value || "").trim().toLowerCase()
}

export function matchesDeviceViewTab(device: AutopilotDevice, tab: DeviceViewTab) {
  switch (tab) {
    case "assigned":
      return Boolean(device.profileId || device.policyId)
    case "identity":
      return Boolean(device.hardwareHashPresent || device.productKeyPresent)
    case "oem":
      return Boolean(!device.hardwareHashPresent && !device.productKeyPresent && device.serialNumber && device.manufacturer && device.model)
    case "all":
      return true
  }
}

export function getRegistrationIdentity(device: AutopilotDevice) {
  const hasHardwareHash = Boolean(device.hardwareHashPresent)
  const hasProductKey = Boolean(device.productKeyPresent)
  const hasOemTuple = Boolean(device.serialNumber && device.manufacturer && device.model)

  if (hasHardwareHash && hasProductKey) {
    return { label: "Hash + product ID", tone: "good" as const }
  }

  if (hasHardwareHash) {
    return { label: "Hardware hash", tone: "good" as const }
  }

  if (hasProductKey) {
    return { label: "Windows product ID", tone: "good" as const }
  }

  if (hasOemTuple) {
    return { label: "OEM tuple", tone: "neutral" as const }
  }

  return { label: "Identity not returned", tone: "muted" as const }
}

export function buildFilteredDevices(devices: AutopilotDevice[], filters: DeviceFilters) {
  const search = normalizeText(filters.search)

  return devices.filter((device) => {
    if (filters.deviceGroupId && device.deviceGroupId !== filters.deviceGroupId) {
      return false
    }

    if (filters.manufacturer && device.manufacturer !== filters.manufacturer) {
      return false
    }

    if (filters.model && device.model !== filters.model) {
      return false
    }

    if (search) {
      const haystack = [
        device.serialNumber,
        device.manufacturer,
        device.model,
        device.deviceGroupName,
        device.deviceGroupId,
      ]
        .map((value) => normalizeText(value))
        .join(" ")

      if (!haystack.includes(search)) {
        return false
      }
    }

    return true
  })
}

export function deviceChoices(devices: AutopilotDevice[], key: "model" | "manufacturer") {
  const values = new Set(devices.map(device => device[key]).filter((value): value is string => !!value))
  return Object.fromEntries([...values].sort((a, b) => a.localeCompare(b)).map(value => [value, value]))
}

export function bySerial(devices: AutopilotDevice[], descending: boolean) {
  return [...devices].sort((a, b) => (descending ? -1 : 1) *
    (a.serialNumber || "").localeCompare(b.serialNumber || "", undefined, { sensitivity: "base" }))
}
