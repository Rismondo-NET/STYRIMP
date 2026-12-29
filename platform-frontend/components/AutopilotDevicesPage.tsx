"use client"

import InventoryUpdate from "@/components/InventoryUpdate"
import { useCallback, useEffect, useMemo, useState } from "react"
import { AutopilotOperations, MoveDevicesDialog } from "@/components/AutopilotOperations"
import Modal from "@/components/ui/modal"
import { usePathname, useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import { Match, SearchField } from "@/components/ui/search"
import { keepInAddress } from "@/lib/address"
import { useBusy } from "@/lib/busy"
import { Skeleton } from "@/components/ui/skeleton"
import { ArrowDown, ArrowUp, ArrowUpDown, ChevronLeft, ChevronRight, Download, MoreHorizontal, PlusCircle, RefreshCw, TriangleAlert, ArrowLeftRight, CheckCircle2, ClipboardList, FileSpreadsheet, Filter, Layers, Trash2, Upload, type LucideIcon } from "lucide-react"
import type {
  ApiErrorResponse,
  AutopilotCapabilitiesResponse,
  AutopilotDevice,
  AutopilotDeviceGroup,
  AutopilotDeviceGroupsResponse,
  AutopilotRenameDeviceGroupPreflightResponse,
  AutopilotDevicesResponse,
  AutopilotTrackedWriteResponse,
  AutopilotDeviceGroupTransitionResponse,
} from "@/types/autopilot"
import { formatDateTime } from "@/lib/datetime"
import { notConfirmed, removeDevices, unknownRemoval, unknownWrite, uploadFailures } from "@/lib/autopilot-operations"
import { canChangeDevices } from "@/lib/navigation"
import { buildAutopilotExportCsv } from "@/lib/csv-export"
import { buildSingleDeviceCsv, SINGLE_DEVICE_CSV_HEADER, type SingleDeviceForm as SingleDeviceFormState, type SingleDeviceIdentityMode } from "@/lib/single-device"
import { AutopilotDataRequests, collectAutopilotDevicePages } from "@/lib/autopilot-data"
import type { CustomerListItem } from "@/types/customers"
import type { MeResponse } from "@/types/modules"

type AutopilotDevicesPageProps = {
  mode: "customer" | "admin"
  me: MeResponse
  request?: typeof fetch
  /** Partner pages: the customers to switch to. */
  customers?: readonly CustomerListItem[]
  customerId: string
}

type ActionNotice = {
  tone: "info" | "success" | "error"
  title: string
  message: string
  details?: string[]
}

type DeviceSortKey = "serialNumber" | "manufacturer" | "model" | "productKeyPresent" | "deviceGroupName" | "uploadedDate" | "registration"
type SortDirection = "asc" | "desc"

type AddDeviceEntryMode = "single" | "csv"

// Never sent as an ID: it selects the name field in the upload dialog.
const NEW_GROUP = "//new"

type DeviceFilters = {
  search: string
  deviceGroupId: string
  manufacturer: string
  model: string
}

type DeviceViewTab = "all" | "assigned" | "identity" | "oem"

function buildRenameNotice(result: AutopilotDeviceGroupTransitionResponse): ActionNotice {
  const tone = result.failedCount === 0 ? "success" : result.succeededCount > 0 || result.skippedCount > 0 ? "info" : "error"
  const title = result.failedCount === 0 ? "Rename finished" :
    result.succeededCount > 0 || result.skippedCount > 0 ? "Rename finished with issues" : "Rename failed"
  const message = result.failedCount === 0
    ? "The Device Group was renamed by recreating the Device Group with the new name."
    : "Review the per-device rename results below before making more changes."

  const sourceState = result.sourceDeviceGroupRemoved
    ? "removed"
    : result.sourceDeviceGroupEmpty
      ? "empty"
      : "still has devices"

  return {
    tone,
    title,
    message,
    details: [
      `Source Device Group: ${result.sourceDeviceGroupName || result.sourceDeviceGroupId}`,
      `Target Device Group: ${result.targetDeviceGroupName || result.targetDeviceGroupId}`,
      `Succeeded: ${result.succeededCount}`,
      `Failed: ${result.failedCount}`,
      ...(result.skippedCount > 0 ? [`Skipped: ${result.skippedCount}`] : []),
      `Source Device Group after completion: ${sourceState}`,
      `Target contains all expected devices: ${result.targetContainsAllExpectedDevices ? "Yes" : "No"}`,
      ...result.notes,
      ...result.results.map((item) => `${item.serialNumber || item.deviceId} (${item.status}): ${item.userErrorReason}`),
    ],
  }
}

const CSV_HELP_TEXT = "Each row must use a supported Partner Center identity mode. For serial/manufacturer/model registration, manufacturer and model must match OEM or Partner Center values exactly. Friendly marketing names may fail."
const EMPTY_MESSAGE = "No Partner Center-registered Autopilot devices were found."
const AUTOPILOT_TEMPLATE_URL = "/api/v1/devices/autopilot/template"
const MAX_UPLOAD_FILE_SIZE_BYTES = 10 * 1024 * 1024
const PAGE_SIZE_OPTIONS = [10, 25, 50, 100]
const EMPTY_FILTERS: DeviceFilters = {
  search: "",
  deviceGroupId: "",
  manufacturer: "",
  model: "",
}

function normalizeText(value: string | null | undefined) {
  return (value || "").trim().toLowerCase()
}

function formatFileSize(bytes: number) {
  if (bytes >= 1024 * 1024) {
    return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
  }

  if (bytes >= 1024) {
    return `${Math.ceil(bytes / 1024)} KB`
  }

  return `${bytes} B`
}

function validateCsvFile(file: File | null) {
  if (!file) {
    return null
  }

  if (file.size > MAX_UPLOAD_FILE_SIZE_BYTES) {
    return "CSV uploads are limited to 10 MB. Split the file and try again."
  }

  const lowerName = file.name.toLowerCase()
  const isCsv = lowerName.endsWith(".csv") || file.type === "text/csv" || file.type === "application/vnd.ms-excel" || file.type === ""
  if (!isCsv) {
    return "Choose a CSV file using the Autopilot template."
  }

  return null
}

function matchesDeviceViewTab(device: AutopilotDevice, tab: DeviceViewTab) {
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

function getRegistrationIdentity(device: AutopilotDevice) {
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

function createEmptySingleDeviceForm(): SingleDeviceFormState {
  return {
    serialNumber: "",
    windowsProductId: "",
    hardwareHash: "",
    manufacturer: "",
    model: "",
  }
}

function trimSingleDeviceForm(input: SingleDeviceFormState): SingleDeviceFormState {
  return {
    serialNumber: input.serialNumber.trim(),
    windowsProductId: input.windowsProductId.trim(),
    hardwareHash: input.hardwareHash.trim(),
    manufacturer: input.manufacturer.trim(),
    model: input.model.trim(),
  }
}

function validateSingleDeviceForm(input: SingleDeviceFormState, mode: SingleDeviceIdentityMode) {
  const trimmed = trimSingleDeviceForm(input)

  if (mode === "hardwareHash") {
    return trimmed.hardwareHash ? null : "Hardware hash is required for this identity mode."
  }

  if (mode === "windowsProductId") {
    return trimmed.windowsProductId ? null : "Windows product ID is required for this identity mode."
  }

  if (trimmed.serialNumber && trimmed.manufacturer && trimmed.model) {
    return null
  }

  return "To identify a device by serial number, include the serial number, manufacturer and model."
}



function isSingleDeviceModeReady(mode: SingleDeviceIdentityMode, input: SingleDeviceFormState) {
  const trimmed = trimSingleDeviceForm(input)

  switch (mode) {
    case "hardwareHash":
      return trimmed.hardwareHash.length > 0
    case "windowsProductId":
      return trimmed.windowsProductId.length > 0
    case "serial":
      return trimmed.serialNumber.length > 0 && trimmed.manufacturer.length > 0 && trimmed.model.length > 0
  }
}

function createSingleDeviceCsvFile(input: SingleDeviceFormState, mode: SingleDeviceIdentityMode) {
  return new File([buildSingleDeviceCsv(input, mode)], "single-autopilot-device.csv", { type: "text/csv;charset=utf-8" })
}

async function readJson<T>(response: Response): Promise<T | null> {
  return response.json().catch(() => null)
}

function isApiError(payload: unknown): payload is ApiErrorResponse {
  return typeof payload === "object" && payload !== null && ("message" in payload || "error" in payload)
}

function getApiErrorMessage(payload: unknown, fallback: string) {
  if (isApiError(payload)) {
    const code = payload.error?.code || ""
    const message = payload.error?.message || payload.message || ""

    if (code === "PARTNER_CENTER_AUTHORIZATION_FAILED") {
      return "Partner Center access is not available for this action. Please contact support."
    }

    if (message.includes("ZtdDeviceNotFound") || message.includes("could not find this device")) {
      return "Partner Center could not find this device using the provided values. Check the OEM-provided manufacturer, model, serial, product key, or hardware hash and try again."
    }

    if (message) {
      return message
    }
  }

  return fallback
}

function buildBasePath(mode: "customer" | "admin", customerId: string) {
  return mode === "admin"
    ? `/api/v1/admin/customers/${customerId}/devices/autopilot`
    : `/api/v1/customers/${customerId}/devices/autopilot`
}

function buildFilteredDevices(devices: AutopilotDevice[], filters: DeviceFilters) {
  const search = normalizeText(filters.search)

  return devices.filter((device) => {
    if (filters.deviceGroupId && device.deviceGroupId !== filters.deviceGroupId) {
      return false
    }

    if (filters.manufacturer && !normalizeText(device.manufacturer).includes(normalizeText(filters.manufacturer))) {
      return false
    }

    if (filters.model && !normalizeText(device.model).includes(normalizeText(filters.model))) {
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

function compareText(left: string | null | undefined, right: string | null | undefined) {
  return (left || "").localeCompare(right || "", undefined, { sensitivity: "base" })
}

function sortDevices(devices: AutopilotDevice[], sortKey: DeviceSortKey, direction: SortDirection) {
  const multiplier = direction === "asc" ? 1 : -1

  return [...devices].sort((left, right) => {
    let comparison = 0

    switch (sortKey) {
      case "serialNumber":
        comparison = compareText(left.serialNumber, right.serialNumber)
        break
      case "manufacturer":
        comparison = compareText(left.manufacturer, right.manufacturer) || compareText(left.model, right.model)
        break
      case "model":
        comparison = compareText(left.model, right.model)
        break
      case "productKeyPresent":
        comparison = Number(left.productKeyPresent) - Number(right.productKeyPresent)
        break
      case "deviceGroupName":
        comparison = compareText(left.deviceGroupName || left.deviceGroupId, right.deviceGroupName || right.deviceGroupId)
        break
      case "registration":
        comparison = compareText(getRegistrationIdentity(left).label, getRegistrationIdentity(right).label)
        break
      case "uploadedDate": {
        const leftTime = left.uploadedDate ? new Date(left.uploadedDate).getTime() : 0
        const rightTime = right.uploadedDate ? new Date(right.uploadedDate).getTime() : 0
        comparison = leftTime - rightTime
        break
      }
    }

    if (comparison === 0) {
      comparison = compareText(left.serialNumber, right.serialNumber)
    }

    return comparison * multiplier
  })
}

function downloadVisibleRows(rows: AutopilotDevice[]) {
  const blob = new Blob([buildAutopilotExportCsv(rows)], { type: "text/csv;charset=utf-8" })
  const url = window.URL.createObjectURL(blob)
  const link = document.createElement("a")
  link.href = url
  link.download = "autopilot-devices.csv"
  link.hidden = true
  document.body.appendChild(link)
  link.click()
  link.remove()
  window.setTimeout(() => window.URL.revokeObjectURL(url), 1000)
}


function describeDeviceSource(device: AutopilotDevice) {
  if (device.snapshotSyncedAt) {
    return `From last sync, ${formatDateTime(device.snapshotSyncedAt)}`
  }

  return device.source === "partner_center" ? "Partner Center-visible" : device.source
}

function TableSkeleton() {
  return (
    <div className="table-skeleton">
      {Array.from({ length: 6 }).map((_, index) => (
        <div key={index} className="table-skeleton-row">
          <Skeleton className="table-skeleton-checkbox" />
          <Skeleton className="table-skeleton-cell table-skeleton-cell-wide" />
          <Skeleton className="table-skeleton-cell" />
          <Skeleton className="table-skeleton-cell" />
          <Skeleton className="table-skeleton-cell" />
          <Skeleton className="table-skeleton-cell" />
        </div>
      ))}
    </div>
  )
}

type IconProps = {
  className?: string
}

function createInlineIcon(Icon: LucideIcon) {
  return function InlineIcon({ className }: IconProps) {
    return <Icon aria-hidden="true" className={className || "ui-inline-icon"} />
  }
}

const UploadIcon = createInlineIcon(Upload)
const DeviceGroupIcon = createInlineIcon(Layers)
const MoveIcon = createInlineIcon(ArrowLeftRight)
const TrashIcon = createInlineIcon(Trash2)
const FormIcon = createInlineIcon(ClipboardList)
const CsvIcon = createInlineIcon(FileSpreadsheet)
const FilterIcon = createInlineIcon(Filter)

export default function AutopilotDevicesPage({ mode, me, customers = [], customerId: selectedCustomerId, request: requestData = fetch }: AutopilotDevicesPageProps) {
  const searchParams = useSearchParams()
  const pathname = usePathname()
  const [dataRequests] = useState(() => new AutopilotDataRequests())
  const [capabilities, setCapabilities] = useState<AutopilotCapabilitiesResponse | null>(null)
  const [deviceGroups, setDeviceGroups] = useState<AutopilotDeviceGroup[]>([])
  const [devices, setDevices] = useState<AutopilotDevice[]>([])
  const [isLoading, setIsLoading] = useState(true)
  const [isRefreshing, setIsRefreshing] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [devicesError, setDevicesError] = useState<string | null>(null)
  const [savedCopy, setSavedCopy] = useState<{ id: string; at: string | null } | null>(null)
  const [devicesNotice, setDevicesNotice] = useState<string | null>(null)
  const [lastRefreshedAt, setLastRefreshedAt] = useState<string | null>(null)
  const [selectedIds, setSelectedIds] = useState<string[]>([])
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(10)
  const [filters, setFilters] = useState<DeviceFilters>(EMPTY_FILTERS)
  const [workspaceView, setWorkspaceView] = useState<"devices" | "groups" | "operations">(() => {
    const tab = searchParams.get("tab")
    return tab === "groups" || (tab === "operations" && canChangeDevices(me.roles)) ? tab : "devices"
  })
  const [showFilters, setShowFilters] = useState(false)
  const [activeDeviceView, setActiveDeviceView] = useState<DeviceViewTab>("all")
  const [actionNotice, setActionNotice] = useState<ActionNotice | null>(null)
  const [isAddModalOpen, setIsAddModalOpen] = useState(false)
  const [isRemoveModalOpen, setIsRemoveModalOpen] = useState(false)
  const [isMoveModalOpen, setIsMoveModalOpen] = useState(false)
  const [isRenameModalOpen, setIsRenameModalOpen] = useState(false)
  const [addDeviceGroupId, setAddDeviceGroupId] = useState("")
  const [createDeviceGroupName, setCreateDeviceGroupName] = useState("")
  const [operationId, setOperationId] = useState("")
  const [renameDeviceGroupId, setRenameDeviceGroupId] = useState("")
  const [renameSourceDeviceGroup, setRenameSourceDeviceGroup] = useState<AutopilotDeviceGroup | null>(null)
  const [renamePreflight, setRenamePreflight] = useState<AutopilotRenameDeviceGroupPreflightResponse | null>(null)
  const [isCheckingRenamePreflight, setIsCheckingRenamePreflight] = useState(false)
  const [addEntryMode, setAddEntryMode] = useState<AddDeviceEntryMode>("single")
  const [addFile, setAddFile] = useState<File | null>(null)
  const [addModalError, setAddModalError] = useState<string | null>(null)
  const [singleDeviceIdentityMode, setSingleDeviceIdentityMode] = useState<SingleDeviceIdentityMode>("hardwareHash")
  const [singleDeviceForm, setSingleDeviceForm] = useState<SingleDeviceFormState>(createEmptySingleDeviceForm)
  const [addTouchedFields, setAddTouchedFields] = useState<Partial<Record<keyof SingleDeviceFormState, boolean>>>({})
  const [refreshRequired, setRefreshRequired] = useState(false)
  const [isSubmittingAdd, setIsSubmittingAdd] = useState(false)
  const [isSubmittingRemove, setIsSubmittingRemove] = useState(false)
  const [isSubmittingRename, setIsSubmittingRename] = useState(false)
  const [sortKey, setSortKey] = useState<DeviceSortKey>("uploadedDate")
  const [sortDirection, setSortDirection] = useState<SortDirection>("desc")

  const selectedIdSet = useMemo(() => new Set(selectedIds), [selectedIds])

  const sortedDeviceGroups = useMemo(
    () => [...deviceGroups].sort((left, right) => left.deviceGroupName.localeCompare(right.deviceGroupName)),
    [deviceGroups],
  )

  const filteredDevices = useMemo(() => buildFilteredDevices(devices, filters), [devices, filters])
  const visibleDevices = useMemo(
    () => filteredDevices.filter((device) => matchesDeviceViewTab(device, activeDeviceView)),
    [activeDeviceView, filteredDevices],
  )
  const sortedVisibleDevices = useMemo(() => sortDevices(visibleDevices, sortKey, sortDirection), [sortDirection, sortKey, visibleDevices])

  const deviceViewTabs = useMemo(
    () => [
      { key: "all" as const, label: "All devices", count: filteredDevices.length },
      { key: "assigned" as const, label: "Assigned", count: filteredDevices.filter((device) => matchesDeviceViewTab(device, "assigned")).length },
      { key: "identity" as const, label: "Hash / key", count: filteredDevices.filter((device) => matchesDeviceViewTab(device, "identity")).length },
      { key: "oem" as const, label: "OEM tuple", count: filteredDevices.filter((device) => matchesDeviceViewTab(device, "oem")).length },
    ],
    [filteredDevices],
  )

  const createDeviceGroupNameTrimmed = createDeviceGroupName.trim()
  const createDeviceGroupAlreadyExists = useMemo(
    () =>
      createDeviceGroupNameTrimmed.length > 0 &&
      sortedDeviceGroups.some(
        (group) =>
          normalizeText(group.deviceGroupId) === normalizeText(createDeviceGroupNameTrimmed) ||
          normalizeText(group.deviceGroupName) === normalizeText(createDeviceGroupNameTrimmed),
      ),
    [createDeviceGroupNameTrimmed, sortedDeviceGroups],
  )

  const isNewGroup = addDeviceGroupId === NEW_GROUP
  const uploadGroupReady = isNewGroup ? createDeviceGroupNameTrimmed.length > 0 && !createDeviceGroupAlreadyExists : Boolean(addDeviceGroupId)

  const singleDeviceModeReady = isSingleDeviceModeReady(singleDeviceIdentityMode, singleDeviceForm)

  const pageCount = Math.max(1, Math.ceil(sortedVisibleDevices.length / pageSize))
  const safePage = Math.min(page, pageCount)
  const pageStart = (safePage - 1) * pageSize
  const pageDevices = sortedVisibleDevices.slice(pageStart, pageStart + pageSize)

  const hiddenSelectedCount = useMemo(
    () => selectedIds.filter((deviceId) => !visibleDevices.some((device) => device.id === deviceId)).length,
    [selectedIds, visibleDevices],
  )

  const selectedDevices = useMemo(
    () => devices.filter((device) => selectedIdSet.has(device.id)),
    [devices, selectedIdSet],
  )

  const allCurrentPageSelected = pageDevices.length > 0 && pageDevices.every((device) => selectedIdSet.has(device.id))

  const fetchAllDevices = useCallback((basePath: string, signal: AbortSignal) =>
    collectAutopilotDevicePages(async (cursor) => {
      const params = new URLSearchParams({ limit: "200" })
      if (cursor) params.set("cursor", cursor)
      const response = await requestData(`${basePath}/devices?${params.toString()}`, {
        cache: "no-store",
        signal,
      })
      const payload = await readJson<AutopilotDevicesResponse | ApiErrorResponse>(response)
      if (!response.ok) {
        throw new Error(getApiErrorMessage(payload, "Could not load Autopilot devices right now. Please try again."))
      }
      return payload as AutopilotDevicesResponse
    }), [requestData])

  const showDevices = useCallback((id: string, list: Awaited<ReturnType<typeof collectAutopilotDevicePages>>) => {
    const groups = list.unavailableDeviceGroups
    setDevices(list.items)
    setDevicesNotice(groups.length ? list.message : null)
    setSavedCopy(groups.length ? { id, at: groups.flatMap(group => group.snapshotSyncedAt ? [group.snapshotSyncedAt] : []).sort()[0] ?? null } : null)
  }, [])

  const loadData = useCallback(async (customerId: string, refresh = false) => {
    const basePath = buildBasePath(mode, customerId)
    const request = dataRequests.start(customerId)
    const signal = request.controller.signal

    if (refresh) {
      setIsRefreshing(true)
    } else {
      setIsLoading(true)
    }

    setError(null)
    setDevicesError(null)

    try {
      // A device list failure must not hide Device Groups, which load independently.
      const [capabilitiesResponse, deviceGroupsResponse, deviceListResult] = await Promise.all([
        requestData(`${basePath}/capabilities`, { cache: "no-store", signal }),
        requestData(`${basePath}/device-groups`, { cache: "no-store", signal }),
        fetchAllDevices(basePath, signal).then(
          (value) => ({ ok: true as const, value }),
          (reason: unknown) => ({
            ok: false as const,
            message: reason instanceof Error ? reason.message : "Could not load Autopilot devices right now. Please try again.",
          }),
        ),
      ])

      const capabilitiesPayload = await readJson<AutopilotCapabilitiesResponse | ApiErrorResponse>(capabilitiesResponse)
      if (!capabilitiesResponse.ok) {
        throw new Error(getApiErrorMessage(capabilitiesPayload, "Could not load device capabilities right now. Please try again."))
      }

      const deviceGroupsPayload = await readJson<AutopilotDeviceGroupsResponse | ApiErrorResponse>(deviceGroupsResponse)
      if (!deviceGroupsResponse.ok) {
        throw new Error(getApiErrorMessage(deviceGroupsPayload, "Could not load Device Groups right now. Please try again."))
      }

      if (!dataRequests.isCurrent(request)) return

      setCapabilities(capabilitiesPayload as AutopilotCapabilitiesResponse)
      setDeviceGroups((deviceGroupsPayload as AutopilotDeviceGroupsResponse).items)
      setLastRefreshedAt(new Date().toISOString())

      if (deviceListResult.ok) {
        const deviceList = deviceListResult.value
        showDevices(customerId, deviceList)
        if (!deviceList.unavailableDeviceGroups.length) {
          setRefreshRequired(false)
          setActionNotice(current => current?.message === unknownWrite || current?.message === unknownRemoval
            ? { ...current, message: `Device list refreshed. Check ${current.message === unknownRemoval ? "Activity" : "Operations"} before trying again.` } : current)
          const loaded = new Set(deviceList.items.map(device => device.id))
          setSelectedIds(current => current.filter(id => loaded.has(id)))
        }
      } else {
        setDevices([])
        setDevicesNotice(null)
        setSavedCopy(null)
        setDevicesError(deviceListResult.message)
      }
    } catch (loadError) {
      if (!dataRequests.isCurrent(request)) return
      setCapabilities(null)
      setDeviceGroups([])
      setDevices([])
      setDevicesNotice(null)
      setSavedCopy(null)
      setError(loadError instanceof Error ? loadError.message : "Could not load Autopilot devices right now. Please try again.")
    } finally {
      if (dataRequests.isCurrent(request)) {
        setIsLoading(false)
        setIsRefreshing(false)
      }
    }
  }, [dataRequests, fetchAllDevices, mode, requestData, showDevices])

  useEffect(() => {
    void loadData(selectedCustomerId)
    return () => dataRequests.cancel()
  }, [dataRequests, loadData, selectedCustomerId])

  useEffect(() => {
    setPage(1)
  }, [activeDeviceView, filters, pageSize, selectedCustomerId])

  async function reloadSavedDevices() {
    // A background check must not cancel an operator's refresh or clear a selection on failure.
    if (isLoading || isRefreshing) return
    const request = dataRequests.start(selectedCustomerId)
    try {
      const list = await fetchAllDevices(buildBasePath(mode, selectedCustomerId), request.controller.signal)
      if (!dataRequests.isCurrent(request)) return
      showDevices(selectedCustomerId, list)
      setLastRefreshedAt(new Date().toISOString())
    } catch {
      if (dataRequests.isCurrent(request)) setDevicesNotice("Could not reload devices. The previous list is still shown.")
    }
  }

  async function refreshCurrentCustomer() {
    if (!selectedCustomerId) {
      return
    }

    await loadData(selectedCustomerId, true)
  }

  async function loadRenamePreflight(deviceGroup: AutopilotDeviceGroup) {
    if (!selectedCustomerId) {
      return
    }

    setIsCheckingRenamePreflight(true)
    setRenamePreflight(null)

    const response = await requestData(
      `${buildBasePath(mode, selectedCustomerId)}/device-groups/${encodeURIComponent(deviceGroup.deviceGroupId)}/rename-preflight`,
      { cache: "no-store" },
    )

    const payload = await readJson<AutopilotRenameDeviceGroupPreflightResponse | ApiErrorResponse>(response)
    if (!response.ok) {
      setRenamePreflight({
        sourceDeviceGroupId: deviceGroup.deviceGroupId,
        sourceDeviceGroupName: deviceGroup.deviceGroupName,
        deviceCount: deviceGroup.deviceCount ?? 0,
        canRename: false,
        blockingMessage: getApiErrorMessage(payload, "Could not load rename readiness right now."),
      })
      setIsCheckingRenamePreflight(false)
      return
    }

    setRenamePreflight(payload as AutopilotRenameDeviceGroupPreflightResponse)
    setIsCheckingRenamePreflight(false)
  }

  function openRenameModal(deviceGroup: AutopilotDeviceGroup) {
    setRenameSourceDeviceGroup(deviceGroup)
    setRenameDeviceGroupId(deviceGroup.deviceGroupId)
    setRenamePreflight(null)
    setIsRenameModalOpen(true)
    void loadRenamePreflight(deviceGroup)
  }

  function toggleSort(nextSortKey: DeviceSortKey) {
    if (sortKey === nextSortKey) {
      setSortDirection((current) => (current === "asc" ? "desc" : "asc"))
      return
    }

    setSortKey(nextSortKey)
    setSortDirection(nextSortKey === "uploadedDate" ? "desc" : "asc")
  }

  function getSortIndicator(key: DeviceSortKey) {
    if (sortKey !== key) return <ArrowUpDown aria-hidden="true" />
    return sortDirection === "asc" ? <ArrowUp aria-hidden="true" /> : <ArrowDown aria-hidden="true" />
  }

  function toggleDevice(deviceId: string, checked: boolean) {
    setSelectedIds((current) => {
      const next = new Set(current)
      if (checked) {
        next.add(deviceId)
      } else {
        next.delete(deviceId)
      }
      return Array.from(next)
    })
  }

  function toggleCurrentPage(checked: boolean) {
    setSelectedIds((current) => {
      const next = new Set(current)
      for (const device of pageDevices) {
        if (checked) {
          next.add(device.id)
        } else {
          next.delete(device.id)
        }
      }
      return Array.from(next)
    })
  }

  function resetAddDevicesModal() {
    setIsAddModalOpen(false)
    setAddEntryMode("single")
    setSingleDeviceIdentityMode("hardwareHash")
    setAddFile(null)
    setAddModalError(null)
    setSingleDeviceForm(createEmptySingleDeviceForm())
    setAddTouchedFields({})
  }

  async function handleAddDevicesSubmit(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()

    if (isSubmittingAdd || refreshRequired || !selectedCustomerId || !uploadGroupReady) {
      return
    }

    let uploadFile = addFile

    if (addEntryMode === "single") {
      const validationError = validateSingleDeviceForm(singleDeviceForm, singleDeviceIdentityMode)
      if (validationError) {
        setAddModalError(validationError)
        return
      }

      uploadFile = createSingleDeviceCsvFile(singleDeviceForm, singleDeviceIdentityMode)
    }

    if (!uploadFile) {
      setAddModalError("Please choose a CSV file to upload.")
      return
    }

    const fileValidationError = validateCsvFile(uploadFile)
    if (fileValidationError) {
      setAddModalError(fileValidationError)
      return
    }

    setIsSubmittingAdd(true)
    setActionNotice(null)
    setAddModalError(null)

    try {
      const formData = new FormData()
      formData.set("file", uploadFile)
      if (isNewGroup) {
        formData.set("deviceGroupId", createDeviceGroupNameTrimmed)
        formData.set("deviceGroupName", createDeviceGroupNameTrimmed)
      }

      const response = await requestData(
        `${buildBasePath(mode, selectedCustomerId)}/device-groups${isNewGroup ? "" : `/${encodeURIComponent(addDeviceGroupId)}/devices/upload`}`,
        {
          method: "POST",
          body: formData,
        },
      )

      const payload = await readJson<AutopilotTrackedWriteResponse | ApiErrorResponse>(response)

      if (!payload || notConfirmed(response.status, payload)) throw new Error()
      if (!response.ok) {
        const message = getApiErrorMessage(payload, isNewGroup ? "Could not create the Device Group right now. Please try again." : "Could not add devices right now. Please try again.")
        setAddModalError(message)
        const details = uploadFailures((payload as ApiErrorResponse).error?.details)
        setActionNotice({ tone: "error", title: isNewGroup ? "Create Device Group failed" : "Add devices failed", message, details })
        return
      }

      const result = payload as AutopilotTrackedWriteResponse
      if (!result.operationId && !["accepted", "success", "completed"].includes(result.status)) throw new Error()
      if (result.operationId) showOperation(result.operationId, false)
      else setActionNotice({
        tone: result.status === "accepted" ? "info" : "success",
        title: result.status === "accepted" ? "Request accepted" : isNewGroup ? "Device Group created" : addEntryMode === "single" ? "Device submitted" : "Devices submitted",
        message: result.message || "Partner Center accepted the request.",
        details: [
          `Device Group: ${result.deviceGroupName || result.deviceGroupId}`,
          `Requested devices: ${result.requestedCount}`,
          `Status: ${result.status}`,
        ],
      })

      resetAddDevicesModal()
      await refreshCurrentCustomer()
    } catch {
      setRefreshRequired(true)
      resetAddDevicesModal()
      setActionNotice({ tone: "error", title: "Upload not confirmed", message: unknownWrite })
    } finally {
      setIsSubmittingAdd(false)
    }
  }

  function showOperation(id: string, clearSelection = true) {
    setActionNotice(null)
    setIsMoveModalOpen(false)
    if (clearSelection) setSelectedIds([])
    setOperationId(id)
    setWorkspaceView("operations")
    window.requestAnimationFrame(() => document.getElementById("autopilot-tab-operations")?.focus())
  }

  async function handleRenameDeviceGroup(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()

    if (!selectedCustomerId || !renameSourceDeviceGroup || !renameDeviceGroupId.trim()) {
      return
    }

    setIsSubmittingRename(true)
    setActionNotice(null)

    const response = await requestData(
      `${buildBasePath(mode, selectedCustomerId)}/device-groups/${encodeURIComponent(renameSourceDeviceGroup.deviceGroupId)}/rename`,
      {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
        },
        body: JSON.stringify({
          newDeviceGroupId: renameDeviceGroupId.trim(),
        }),
      },
    )

    const payload = await readJson<AutopilotDeviceGroupTransitionResponse | ApiErrorResponse>(response)

    if (!response.ok) {
      setActionNotice({
        tone: "error",
        title: "Rename failed",
        message: getApiErrorMessage(payload, "Could not rename the Device Group right now. Please try again."),
      })
      setIsSubmittingRename(false)
      return
    }

    const result = payload as AutopilotDeviceGroupTransitionResponse
    setActionNotice(buildRenameNotice(result))
    setIsSubmittingRename(false)
    setIsRenameModalOpen(false)
    setRenameDeviceGroupId("")
    setRenameSourceDeviceGroup(null)
    setRenamePreflight(null)
    setSelectedIds([])
    await refreshCurrentCustomer()
  }

  async function handleRemoveSelected() {
    if (isSubmittingRemove || refreshRequired || !selectedCustomerId || !selectedDevices.length) return
    setIsSubmittingRemove(true)
    setActionNotice(null)
    try {
      const { removed, failures, notes, uncertain } = await removeDevices(selectedDevices, buildBasePath(mode, selectedCustomerId), requestData)
      setSelectedIds(current => current.filter(id => !removed.has(id)))
      setActionNotice({
        tone: failures.length ? "error" : "success",
        title: failures.length ? "Removal needs attention" : "Devices removed",
        message: uncertain ? unknownRemoval : failures.length ? "Review the devices that could not be removed." : "The selected devices were removed.",
        details: [`Removed: ${removed.size}`, ...notes, ...failures],
      })
      if (uncertain) setRefreshRequired(true)
      else if (removed.size) await refreshCurrentCustomer()
    } finally {
      setIsSubmittingRemove(false)
      setIsRemoveModalOpen(false)
    }
  }

  const selectedGroupsSummary = useMemo(() => {
    const counts = selectedDevices.reduce<Record<string, number>>((accumulator, device) => {
      accumulator[device.deviceGroupName] = (accumulator[device.deviceGroupName] || 0) + 1
      return accumulator
    }, {})

    return Object.entries(counts).map(([groupName, count]) => `${groupName} (${count})`)
  }, [selectedDevices])

  const selectedGroupsThatMayDisappear = useMemo(() => {
    const selectedCounts = selectedDevices.reduce<Record<string, number>>((accumulator, device) => {
      accumulator[device.deviceGroupId] = (accumulator[device.deviceGroupId] || 0) + 1
      return accumulator
    }, {})

    return deviceGroups
      .filter((group) => selectedCounts[group.deviceGroupId] && selectedCounts[group.deviceGroupId] >= group.deviceCount)
      .map((group) => group.deviceGroupName)
  }, [deviceGroups, selectedDevices])

  const assignedCount = devices.filter((device) => device.profileId || device.policyId).length

  const filtersApplied = Boolean(filters.search || filters.deviceGroupId || filters.manufacturer || filters.model || activeDeviceView !== "all")
  // While the next customer loads, this page still belongs to the previous one.
  useBusy(isSubmittingAdd || isSubmittingRemove || isSubmittingRename)
  const canUseOperations = canChangeDevices(me.roles)
  const canWriteDevices = canUseOperations && !refreshRequired && !isRefreshing
  const canStartUpload = canWriteDevices && (sortedDeviceGroups.length > 0 || Boolean(capabilities?.canCreateDeviceGroup && !error && !isLoading))
  const paginationPages = [...new Set([1, safePage - 1, safePage, safePage + 1, pageCount])].filter((value) => value >= 1 && value <= pageCount)

  const tabs = (["devices", "groups", "operations"] as const).filter((tab) => tab !== "operations" || canUseOperations)
  function changeView(view: typeof workspaceView) {
    if (workspaceView === "operations" && view !== "operations") void refreshCurrentCustomer()
    if (view === "operations") setOperationId("")
    setWorkspaceView(view)
    keepInAddress({ tab: view === "devices" ? "" : view })
  }

  function openUpload(entryMode: AddDeviceEntryMode, groupId = sortedDeviceGroups[0]?.deviceGroupId || (capabilities?.canCreateDeviceGroup ? NEW_GROUP : "")) {
    setCreateDeviceGroupName("")
    setAddDeviceGroupId(groupId)
    setAddEntryMode(entryMode)
    setSingleDeviceIdentityMode("hardwareHash")
    setSingleDeviceForm(createEmptySingleDeviceForm())
    setAddTouchedFields({})
    setAddFile(null)
    setAddModalError(null)
    setIsAddModalOpen(true)
  }

  useEffect(() => {
    if (searchParams.get("upload") !== "single" || isLoading) return
    // A partner link has to name the customer that receives the device.
    if (mode === "admin" && !searchParams.get("customerId")) return
    if (!canWriteDevices || !capabilities?.canUploadToExistingDeviceGroup || !sortedDeviceGroups.length) return
    const frame = window.requestAnimationFrame(() => {
      setAddDeviceGroupId(sortedDeviceGroups[0].deviceGroupId)
      setAddEntryMode("single")
      setIsAddModalOpen(true)
      // The request is used up, so the same link works again after the form was closed.
      const rest = new URLSearchParams(searchParams)
      rest.delete("upload")
      window.history.replaceState(null, "", rest.size ? `${pathname}?${rest}` : pathname)
    })
    return () => window.cancelAnimationFrame(frame)
  }, [searchParams, pathname, mode, isLoading, canWriteDevices, capabilities, sortedDeviceGroups])

  return (
    <div className={"portal-page-stack autopilot-devices-page" + (mode === "admin" ? " autopilot-devices-page-admin" : "")}>
      <header className="autopilot-page-header">
        <div>
          <h1 className="page-heading">Devices</h1>
          <div className="autopilot-stats" aria-live="polite">
            {isLoading ? <span>Loading devices...</span> : <><span><b>{devicesError || error ? "Unavailable" : devices.length}</b> devices</span><span><b>{error ? "Unavailable" : deviceGroups.length}</b> Device Groups</span><span><b>{devicesError || error ? "Unavailable" : assignedCount}</b> assigned</span></>}
            <span>Last refresh {formatDateTime(lastRefreshedAt, "Not refreshed yet")}
              {savedCopy?.id === selectedCustomerId && <InventoryUpdate customerId={selectedCustomerId} area="devices" admin={mode === "admin"} at={savedCopy.at} reload={reloadSavedDevices} />}</span>
          </div>
        </div>
        <div className="autopilot-page-actions">
          <Button variant="outline" onClick={() => void refreshCurrentCustomer()} disabled={isRefreshing || !selectedCustomerId}><RefreshCw aria-hidden="true" />{isRefreshing ? "Refreshing devices..." : "Refresh devices"}</Button>
          {capabilities?.canUploadToExistingDeviceGroup ? <><Button variant="outline" onClick={() => openUpload("single")} disabled={!canStartUpload}><PlusCircle aria-hidden="true" />Register device</Button>
          <Button onClick={() => openUpload("csv")} disabled={!canStartUpload}><UploadIcon />Upload CSV</Button></> : null}
        </div>
      </header>
      {capabilities && !capabilities.canUploadToExistingDeviceGroup && !capabilities.canCreateDeviceGroup && !capabilities.canRemoveDevices ? <p className="notice-banner notice-banner-info" role="status">Registering and removing devices is turned off in this installation. Devices can only be viewed.</p> : null}
      {actionNotice ? <div className={"notice-banner notice-banner-" + actionNotice.tone} role="status"><p className="notice-title">{actionNotice.title}</p><p>{actionNotice.message}</p>{actionNotice.details?.length ? <ul>{actionNotice.details.map((detail, i) => <li key={i}>{detail}</li>)}</ul> : null}</div> : null}

      <div className="autopilot-workspace-tabs" role="tablist" aria-label="Autopilot workspace" onKeyDown={(event) => {
        if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return
        event.preventDefault()
        const direction = event.key === "ArrowRight" ? 1 : -1
        const nextView = event.key === "Home" ? tabs[0] : event.key === "End" ? tabs[tabs.length - 1] :
          tabs[(tabs.indexOf(workspaceView) + direction + tabs.length) % tabs.length]
        changeView(nextView)
        document.getElementById("autopilot-tab-" + nextView)?.focus()
      }}>
        <button type="button" id="autopilot-tab-devices" role="tab" aria-controls="autopilot-panel-devices" tabIndex={workspaceView === "devices" ? 0 : -1} aria-selected={workspaceView === "devices"} className={workspaceView === "devices" ? "is-active" : ""} onClick={() => changeView("devices")}>Devices</button>
        <button type="button" id="autopilot-tab-groups" role="tab" aria-controls="autopilot-panel-groups" tabIndex={workspaceView === "groups" ? 0 : -1} aria-selected={workspaceView === "groups"} className={workspaceView === "groups" ? "is-active" : ""} onClick={() => changeView("groups")}>Device Groups</button>
        {canUseOperations ? <button type="button" id="autopilot-tab-operations" role="tab" aria-controls="autopilot-panel-operations"
          tabIndex={workspaceView === "operations" ? 0 : -1} aria-selected={workspaceView === "operations"}
          className={workspaceView === "operations" ? "is-active" : ""} onClick={() => changeView("operations")}>Operations</button> : null}
      </div>

      {workspaceView === "operations" && canUseOperations ?
        <AutopilotOperations key={selectedCustomerId + operationId} basePath={buildBasePath(mode, selectedCustomerId)}
          request={requestData} initialId={operationId} /> :
        workspaceView === "devices" ? <div id="autopilot-panel-devices" className="autopilot-table-region" role="tabpanel" aria-labelledby="autopilot-tab-devices">
        <div className="autopilot-table-actions">
          <SearchField className="autopilot-search-shell" label="Search devices" placeholder="Search serial, model or Device Group" value={filters.search} onChange={(search) => setFilters((current) => ({ ...current, search }))} />
          <select id="device-group-filter" className="ui-input autopilot-group-filter" aria-label="Device group" value={filters.deviceGroupId} onChange={(event) => setFilters((current) => ({ ...current, deviceGroupId: event.target.value }))}><option value="">All groups</option>{sortedDeviceGroups.map((group) => <option key={group.deviceGroupId} value={group.deviceGroupId}>{group.deviceGroupName}</option>)}</select>
          <select className="ui-input" aria-label="Registration" value={activeDeviceView} onChange={(event) => setActiveDeviceView(event.target.value as DeviceViewTab)}>{deviceViewTabs.map((tab) => <option key={tab.key} value={tab.key}>{tab.key === "all" ? "Registration" : tab.label} {tab.key === "all" ? "" : "(" + tab.count + ")"}</option>)}</select>
          <Button variant="outline" onClick={() => setShowFilters((current) => !current)} aria-expanded={showFilters} aria-controls="autopilot-advanced-filters"><FilterIcon />Filters</Button>
          <Button variant="outline" onClick={() => downloadVisibleRows(sortedVisibleDevices)} disabled={sortedVisibleDevices.length === 0}><Download aria-hidden="true" />Export devices</Button>
        </div>
        {showFilters ? <div id="autopilot-advanced-filters" className="autopilot-advanced-filters">
          <label><span className="field-label">Manufacturer</span><input id="manufacturer-filter" className="ui-input" value={filters.manufacturer} onChange={(event) => setFilters((current) => ({ ...current, manufacturer: event.target.value }))} placeholder="Filter by manufacturer" /></label>
          <label><span className="field-label">Model</span><input id="model-filter" className="ui-input" value={filters.model} onChange={(event) => setFilters((current) => ({ ...current, model: event.target.value }))} placeholder="Filter by model" /></label>
          <Button variant="ghost" onClick={() => { setFilters(EMPTY_FILTERS); setActiveDeviceView("all") }} disabled={!filtersApplied}>Clear filters</Button>
        </div> : null}
        {selectedDevices.length > 0 ? <div className="autopilot-selection-bar" role="status"><span>{selectedDevices.length} selected{hiddenSelectedCount > 0 ? " (" + hiddenSelectedCount + " outside this view)" : ""}</span><div className="autopilot-selection-actions">
          {capabilities?.canRemoveDevices ? <Button variant="outline" size="sm" onClick={() => setIsRemoveModalOpen(true)} disabled={!canWriteDevices}><TrashIcon />Remove selected</Button> : null}
          {capabilities?.canMoveDevicesBetweenGroups && canWriteDevices ? <>
            <Button variant="outline" size="sm" onClick={() => setIsMoveModalOpen(true)}
              disabled={selectedDevices.length > 100 || selectedDevices.some((device) => device.snapshotSyncedAt)}>
              <MoveIcon />Move selected
            </Button>
            {selectedDevices.length > 100 ? <span>Select up to 100 devices to move.</span> :
              selectedDevices.some((device) => device.snapshotSyncedAt) ? <span>Refresh devices to replace saved copies before moving.</span> : null}
          </> : null}
          <Button variant="ghost" size="sm" onClick={() => setSelectedIds([])}>Clear selection</Button>
        </div></div> : null}
        {devicesNotice && !error ? <div className="notice-banner notice-banner-warning" role="status"><TriangleAlert aria-hidden="true" /><p>{devicesNotice}</p></div> : null}
        {error || devicesError ? <div className="empty-panel"><p className="empty-panel-title">Could not load Autopilot devices</p><p className="empty-panel-copy">{error || devicesError}</p><Button variant="outline" onClick={() => void refreshCurrentCustomer()} disabled={!selectedCustomerId || isRefreshing}>Retry devices</Button></div> :
          isLoading ? <TableSkeleton /> : visibleDevices.length === 0 ? <div className="empty-panel">
            <p className="empty-panel-title">{devices.length > 0 ? "No devices match this view" : devicesNotice ? "No device data available" : "No Autopilot devices"}</p>
            <p className="empty-panel-copy">{devices.length > 0 ? "Clear the filters or choose All devices to see the available devices." : devicesNotice ? "Partner Center did not return current devices, and no synced copy is available. Refresh devices later to try again." : EMPTY_MESSAGE}</p>
            {devices.length > 0 ? <Button variant="outline" onClick={() => { setFilters(EMPTY_FILTERS); setActiveDeviceView("all") }}>Clear filters</Button> : null}
          </div> : <>
            <div className="table-wrap autopilot-table-wrap"><table className="ui-table autopilot-table autopilot-device-table"><thead><tr>
              <th className="checkbox-column"><input type="checkbox" checked={allCurrentPageSelected} onChange={(event) => toggleCurrentPage(event.target.checked)} aria-label="Select current page" /></th>
              <th scope="col" aria-sort={sortKey === "serialNumber" ? sortDirection === "asc" ? "ascending" : "descending" : undefined}><button type="button" className="table-sort-button" onClick={() => toggleSort("serialNumber")}>Serial<span className="table-sort-indicator">{getSortIndicator("serialNumber")}</span></button></th>
              <th scope="col" aria-sort={sortKey === "manufacturer" ? sortDirection === "asc" ? "ascending" : "descending" : undefined}><button type="button" className="table-sort-button" onClick={() => toggleSort("manufacturer")}>Device<span className="table-sort-indicator">{getSortIndicator("manufacturer")}</span></button></th>
              <th scope="col" aria-sort={sortKey === "deviceGroupName" ? sortDirection === "asc" ? "ascending" : "descending" : undefined}><button type="button" className="table-sort-button" onClick={() => toggleSort("deviceGroupName")}>Device Group<span className="table-sort-indicator">{getSortIndicator("deviceGroupName")}</span></button></th>
              <th scope="col" aria-sort={sortKey === "registration" ? sortDirection === "asc" ? "ascending" : "descending" : undefined}><button type="button" className="table-sort-button" onClick={() => toggleSort("registration")}>Registration<span className="table-sort-indicator">{getSortIndicator("registration")}</span></button></th>
              <th scope="col" aria-sort={sortKey === "uploadedDate" ? sortDirection === "asc" ? "ascending" : "descending" : undefined}><button type="button" className="table-sort-button" onClick={() => toggleSort("uploadedDate")}>Uploaded<span className="table-sort-indicator">{getSortIndicator("uploadedDate")}</span></button></th>
            </tr></thead><tbody>
              {pageDevices.map((device) => {
                const identity = getRegistrationIdentity(device)
                const selected = selectedIdSet.has(device.id)
                return <tr key={device.id} className={selected ? "is-selected" : undefined}>
                  <td className="checkbox-column"><input type="checkbox" checked={selected} onChange={(event) => toggleDevice(device.id, event.target.checked)} aria-label={"Select " + (device.serialNumber || device.id)} /></td>
                  <td><div className="autopilot-serial">{device.serialNumber ? <Match text={device.serialNumber} query={filters.search} /> : "Not available"}</div></td>
                  <td data-label="Device"><div><div className="table-primary-text">{device.model ? <Match text={device.model} query={filters.search} /> : "Model not returned"}</div><div className="table-secondary-text">{device.manufacturer || "Manufacturer not returned"}</div></div></td>
                  <td data-label="Device Group"><span className="autopilot-group-tag" title={device.deviceGroupId}><Match text={device.deviceGroupName || device.deviceGroupId} query={filters.search} /></span></td>
                  <td data-label="Registration"><span className={"autopilot-registration-status is-" + identity.tone}><span className="autopilot-status-dot" aria-hidden="true" />{identity.label}</span></td>
                  <td data-label="Uploaded"><div><div>{formatDateTime(device.uploadedDate)}</div>{device.snapshotSyncedAt ? <div className="table-secondary-text" title={describeDeviceSource(device)}>Saved copy</div> : null}</div></td>
                </tr>
              })}
            </tbody></table></div>
            <div className="table-pagination-row">
              <div className="autopilot-pagination-summary"><label htmlFor="page-size">Rows per page</label><select id="page-size" className="ui-input" value={pageSize} onChange={(event) => setPageSize(Number(event.target.value))}>{PAGE_SIZE_OPTIONS.map((option) => <option key={option} value={option}>{option}</option>)}</select><span>{pageStart + 1}-{Math.min(pageStart + pageDevices.length, sortedVisibleDevices.length)} of {sortedVisibleDevices.length} devices</span></div>
              <div className="table-pagination-actions"><Button variant="outline" size="sm" onClick={() => setPage((current) => Math.max(1, current - 1))} disabled={safePage === 1} aria-label="Previous page"><ChevronLeft aria-hidden="true" /></Button>
                {paginationPages.map((pageNumber, index) => <span key={pageNumber} className="autopilot-page-number-wrap">{index > 0 && pageNumber > paginationPages[index - 1] + 1 ? <MoreHorizontal aria-hidden="true" /> : null}<Button variant={pageNumber === safePage ? "outline" : "ghost"} size="sm" className={pageNumber === safePage ? "autopilot-page-current" : ""} onClick={() => setPage(pageNumber)} aria-label={"Page " + pageNumber} aria-current={pageNumber === safePage ? "page" : undefined}>{pageNumber}</Button></span>)}
                <Button variant="outline" size="sm" onClick={() => setPage((current) => Math.min(pageCount, current + 1))} disabled={safePage >= pageCount} aria-label="Next page"><ChevronRight aria-hidden="true" /></Button>
              </div>
            </div>
          </>}
      </div> : <div id="autopilot-panel-groups" className="autopilot-groups-region" role="tabpanel" aria-labelledby="autopilot-tab-groups">
        <div className="autopilot-groups-heading">{capabilities?.canCreateDeviceGroup ? <Button variant="outline" onClick={() => openUpload("csv", NEW_GROUP)} disabled={!canStartUpload}><DeviceGroupIcon />Create Device Group</Button> : null}</div>
        {error ? <div className="empty-panel"><p className="empty-panel-title">Could not load Device Groups</p><p className="empty-panel-copy">{error}</p><Button variant="outline" onClick={() => void refreshCurrentCustomer()} disabled={!selectedCustomerId || isRefreshing}>Retry Device Groups</Button></div> : isLoading ? <TableSkeleton /> : sortedDeviceGroups.length === 0 ? <div className="empty-panel"><p className="empty-panel-title">No device groups</p><p className="empty-panel-copy">{capabilities?.canCreateDeviceGroup ? "Create a device group with at least one valid device to start registering devices." : "Partner Center has no device groups for this customer."}</p></div> :
          <div className="table-wrap"><table className="ui-table" aria-label="Device Groups"><thead><tr><th scope="col">Device Group</th><th scope="col">Devices</th><th scope="col">Created</th><th scope="col">Actions</th></tr></thead><tbody>{sortedDeviceGroups.map((group) => <tr key={group.deviceGroupId}><td><span className="autopilot-group-tag" title={group.deviceGroupId}>{group.deviceGroupName}</span><div className="table-secondary-text detail-mono">{group.deviceGroupId}</div></td><td>{group.deviceCount}</td><td>{formatDateTime(group.createdAt)}</td><td><div className="autopilot-group-actions">{capabilities?.canUploadToExistingDeviceGroup ? <Button variant="outline" size="sm" onClick={() => openUpload("single", group.deviceGroupId)} disabled={!canWriteDevices}>Quick upload</Button> : null}{capabilities?.canRenameDeviceGroup ? <Button variant="ghost" size="sm" onClick={() => openRenameModal(group)} disabled title="Renaming device groups is not enabled in this release.">Rename group</Button> : null}</div></td></tr>)}</tbody></table></div>}
        {devicesError ? <div className="notice-banner notice-banner-warning" role="status"><TriangleAlert aria-hidden="true" /><p>{devicesError}</p></div> : null}
      </div>}

      {isAddModalOpen ? (
        <Modal
          title={isNewGroup ? "Create Device Group" : addEntryMode === "single" ? "Quick upload" : "Upload CSV"}
          isBusy={isSubmittingAdd}
          description={isNewGroup ? "Partner Center creates the Device Group together with its first device." : "Add devices to a Partner Center Device Group."}
          onClose={resetAddDevicesModal}
          className="autopilot-modal-card quick-upload-dialog"
          footer={<>
            <p id="add-device-disabled-reason" className="field-helper-text" aria-live="polite">
              {isSubmittingAdd ? "Submitting devices to Partner Center..." : isNewGroup && createDeviceGroupAlreadyExists ? "Choose another name to continue." : !uploadGroupReady ? isNewGroup ? "Enter a name for the Device Group to continue." : "Select a Device Group to continue." : addEntryMode === "csv" && !addFile ? "Choose a CSV file to continue." : addEntryMode === "single" && !singleDeviceModeReady ? singleDeviceIdentityMode === "serial" ? "Enter the serial number, manufacturer and model to continue." : singleDeviceIdentityMode === "hardwareHash" ? "Paste a hardware hash to continue." : "Enter a Windows product ID to continue." : ""}
            </p>
            <Button variant="ghost" onClick={resetAddDevicesModal} disabled={isSubmittingAdd}>Cancel</Button>
            <Button form="add-devices-form" type="submit" aria-describedby="add-device-disabled-reason"
              disabled={isSubmittingAdd || !uploadGroupReady || (addEntryMode === "csv" && !addFile) || (addEntryMode === "single" && !singleDeviceModeReady)}>
              {isSubmittingAdd ? "Submitting devices..." : isNewGroup ? "Create Device Group" : addEntryMode === "single" ? "Add device" : "Upload devices"}
            </Button>
          </>}
        >
          <form id="add-devices-form" className="modal-form" onSubmit={(event) => void handleAddDevicesSubmit(event)}>
            <label>
              <span className="field-label">Device Group</span>
              <select id="add-device-group" className="ui-input" value={addDeviceGroupId} onChange={(event) => { setAddDeviceGroupId(event.target.value); setAddModalError(null) }} required disabled={isSubmittingAdd}>
                <option value="">Select a Device Group</option>
                {sortedDeviceGroups.map((group) => <option key={group.deviceGroupId} value={group.deviceGroupId}>{group.deviceGroupName}</option>)}
                {capabilities?.canCreateDeviceGroup ? <option value={NEW_GROUP}>New Device Group...</option> : null}
              </select>
            </label>
            {isNewGroup ? <div>
              <label className="field-label" htmlFor="create-device-group-name">Device Group name</label>
              <input id="create-device-group-name" className="ui-input" value={createDeviceGroupName} required autoComplete="off" disabled={isSubmittingAdd}
                placeholder="Enter a Device Group name" aria-invalid={createDeviceGroupAlreadyExists}
                aria-describedby={createDeviceGroupAlreadyExists ? "create-device-group-exists" : undefined}
                onChange={(event) => { setCreateDeviceGroupName(event.target.value); setAddModalError(null) }} />
              {createDeviceGroupAlreadyExists ? <p id="create-device-group-exists" className="field-error-text" role="alert">This Device Group already exists. Select it in the list above.</p> : null}
            </div> : null}
            <div>
              <span id="add-device-method-label" className="field-label">Add</span>
              <div className="segmented-control" role="group" aria-labelledby="add-device-method-label">
                {(["single", "csv"] as const).map((entryMode) => <button key={entryMode} type="button" aria-pressed={addEntryMode === entryMode}
                  className={`segmented-control-button${addEntryMode === entryMode ? " is-active" : ""}`} disabled={isSubmittingAdd}
                  onClick={() => { setAddEntryMode(entryMode); setAddModalError(null) }}>
                  {entryMode === "single" ? <FormIcon /> : <UploadIcon />}
                  {entryMode === "single" ? "Single device" : "CSV file"}
                </button>)}
              </div>
            </div>
            {addEntryMode === "single" ? <div className="single-device-manual-form">
              <fieldset className="quick-upload-identity">
                <legend className="field-label">Identify the device by</legend>
                {([
                  { key: "hardwareHash", title: "Hardware hash", hint: "Use the full hash collected from the device." },
                  { key: "windowsProductId", title: "Windows product ID", hint: "Use the trusted Windows product ID." },
                  { key: "serial", title: "Serial number, manufacturer and model", hint: "Use the exact OEM values for all three fields." },
                ] as const).map((option) => <label key={option.key} className={singleDeviceIdentityMode === option.key ? "quick-upload-radio is-active" : "quick-upload-radio"}>
                  <input type="radio" name="device-identity" value={option.key} checked={singleDeviceIdentityMode === option.key} disabled={isSubmittingAdd}
                    aria-describedby={`identity-hint-${option.key}`} onChange={() => { setSingleDeviceIdentityMode(option.key); setAddTouchedFields({}); setAddModalError(null) }} />
                  <span><span>{option.title}</span><span id={`identity-hint-${option.key}`} className="field-helper-text">{option.hint}</span></span>
                </label>)}
              </fieldset>
              <div className="quick-upload-fields">
                {(singleDeviceIdentityMode === "hardwareHash" ? ["hardwareHash"] : singleDeviceIdentityMode === "windowsProductId" ? ["windowsProductId"] : ["serialNumber", "manufacturer", "model"]).map((name) => {
                  const key = name as keyof SingleDeviceFormState
                  const labels = { hardwareHash: "Hardware hash", windowsProductId: "Windows product ID", serialNumber: "Serial number", manufacturer: "Manufacturer", model: "Model" }
                  const placeholders = { hardwareHash: "Paste the full hardware hash", windowsProductId: "Enter the Windows product ID", serialNumber: "Enter the device serial number", manufacturer: "Enter the exact OEM manufacturer", model: "Enter the exact OEM model" }
                  const fieldError = addTouchedFields[key] && !singleDeviceForm[key].trim() ? `${labels[key]} is required. ${placeholders[key]}.` : null
                  const props = {
                    id: `single-device-${key}`, value: singleDeviceForm[key], disabled: isSubmittingAdd,
                    placeholder: placeholders[key], "aria-invalid": Boolean(fieldError), "aria-describedby": fieldError ? `single-device-${key}-error` : undefined,
                    onBlur: () => setAddTouchedFields((current) => ({ ...current, [key]: true })),
                    onChange: (event: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => { setSingleDeviceForm((current) => ({ ...current, [key]: event.target.value })); setAddModalError(null) },
                  }
                  return <div key={key}>
                    <label className="field-label" htmlFor={props.id}>{labels[key]}</label>
                    {key === "hardwareHash" ? <textarea {...props} className="ui-input ui-textarea" rows={3} /> : <input {...props} className="ui-input" />}
                    {fieldError ? <p id={`single-device-${key}-error`} className="field-error-text" role="alert">{fieldError}</p> : null}
                  </div>
                })}
              </div>
            </div> : <div className="quick-upload-csv">
              <div className="autopilot-file-dropzone" onDragOver={(event) => event.preventDefault()} onDrop={(event) => {
                event.preventDefault()
                if (isSubmittingAdd) return
                const file = event.dataTransfer.files?.[0] || null
                const validationError = validateCsvFile(file)
                setAddFile(validationError ? null : file); setAddModalError(validationError)
              }}>
                <CsvIcon className="autopilot-file-dropzone-icon" />
                <span className="autopilot-file-dropzone-title">Drop a CSV file here</span>
                <span className="autopilot-file-dropzone-copy">CSV · 10 MB maximum · 5,000 rows maximum</span>
                <label className="ui-button ui-button-outline ui-button-size-default quick-upload-file-choice">
                  Choose file
                  <input id="add-file" className="autopilot-file-input" type="file" accept=".csv,text/csv" disabled={isSubmittingAdd} aria-label="Choose file"
                    onChange={(event) => {
                      const file = event.target.files?.[0] || null
                      const validationError = validateCsvFile(file)
                      setAddFile(validationError ? null : file); setAddModalError(validationError)
                      event.target.value = ""
                    }} />
                </label>
              </div>
              {addFile ? <div className="autopilot-selected-file"><CheckCircle2 aria-hidden="true" /><span>{addFile.name}</span><strong>{formatFileSize(addFile.size)}</strong></div> : null}
              <a className="summary-link autopilot-template-link" href={AUTOPILOT_TEMPLATE_URL} download><CsvIcon />Download template</a>
            </div>}
            <details className="single-device-requirements">
              <summary>Partner Center requirements</summary>
              <p className="field-helper-text">{CSV_HELP_TEXT}</p>
              <p className="field-helper-text">CSV columns: <span className="detail-mono">{SINGLE_DEVICE_CSV_HEADER}</span></p>
            </details>
            {addModalError && <div className="field-error-text" role="alert">{addModalError}
              {actionNotice?.message === addModalError && actionNotice.details?.length ? <ul>{actionNotice.details.map((line, i) => <li key={i}>{line}</li>)}</ul> : null}
            </div>}
          </form>
        </Modal>
      ) : null}

      {isMoveModalOpen && canWriteDevices && capabilities?.canMoveDevicesBetweenGroups ? (
        <MoveDevicesDialog key={selectedCustomerId} basePath={buildBasePath(mode, selectedCustomerId)}
          request={requestData} devices={selectedDevices} groups={sortedDeviceGroups}
          onClose={() => setIsMoveModalOpen(false)} onStarted={showOperation} />
      ) : null}

      {isRenameModalOpen && renameSourceDeviceGroup ? (
        <Modal
          title="Rename Device Group"
          isBusy={isSubmittingRename}
          description="Rename by recreating the Device Group with the new name."
          onClose={() => {
            setIsRenameModalOpen(false)
            setRenameSourceDeviceGroup(null)
            setRenameDeviceGroupId("")
            setRenamePreflight(null)
          }}
          footer={
            <>
              <Button
                variant="ghost"
                onClick={() => {
                  setIsRenameModalOpen(false)
                  setRenameSourceDeviceGroup(null)
                  setRenameDeviceGroupId("")
                  setRenamePreflight(null)
                }}
                disabled={isSubmittingRename}
              >
                Cancel
              </Button>
              <Button
                form="rename-device-group-form"
                type="submit"
                disabled={
                  isSubmittingRename ||
                  isCheckingRenamePreflight ||
                  renamePreflight?.canRename === false ||
                  !renameDeviceGroupId.trim() ||
                  normalizeText(renameDeviceGroupId) === normalizeText(renameSourceDeviceGroup.deviceGroupId)
                }
              >
                {isSubmittingRename ? "Renaming..." : isCheckingRenamePreflight ? "Checking..." : "Rename Device Group"}
              </Button>
            </>
          }
        >
          <form id="rename-device-group-form" className="modal-form" onSubmit={(event) => void handleRenameDeviceGroup(event)}>
            <div className="confirmation-summary-grid">
              <div>
                <p className="detail-label">Current Device Group</p>
                <p className="detail-value">{renameSourceDeviceGroup.deviceGroupName}</p>
              </div>
              <div>
                <p className="detail-label">Device count</p>
                <p className="detail-value">{renamePreflight?.deviceCount ?? renameSourceDeviceGroup.deviceCount ?? "Not available"}</p>
              </div>
            </div>
            <div>
              <label className="field-label" htmlFor="rename-source-device-group">
                Current Device Group
              </label>
              <input id="rename-source-device-group" className="ui-input" value={renameSourceDeviceGroup.deviceGroupName} readOnly />
            </div>
            <div>
              <label className="field-label" htmlFor="rename-device-group-id">
                New Device Group name
              </label>
              <input
                id="rename-device-group-id"
                className="ui-input"
                value={renameDeviceGroupId}
                onChange={(event) => setRenameDeviceGroupId(event.target.value)}
                placeholder="Enter the new Device Group name"
                required
              />
            </div>
            <p className="field-helper-text">
              Partner Center does not directly rename Device Groups. The platform will recreate the group using the new name by transferring its devices.
            </p>
            {renamePreflight?.canRename === false && renamePreflight.blockingMessage ? (
              <p className="field-error-text">{renamePreflight.blockingMessage}</p>
            ) : null}
          </form>
        </Modal>
      ) : null}

      {isRemoveModalOpen ? (
        <Modal
          title="Remove selected devices"
          isBusy={isSubmittingRemove}
          description="This removes the selected devices from the Partner Center Device Group."
          onClose={() => setIsRemoveModalOpen(false)}
          footer={
            <>
              <Button variant="ghost" onClick={() => setIsRemoveModalOpen(false)} disabled={isSubmittingRemove}>
                Cancel
              </Button>
              <Button variant="destructive" onClick={() => void handleRemoveSelected()} disabled={isSubmittingRemove}>
                {isSubmittingRemove ? "Removing..." : "Remove selected"}
              </Button>
            </>
          }
        >
          <div className="modal-form">
            <div className="confirmation-summary-grid">
              <div>
                <p className="detail-label">Selected devices</p>
                <p className="detail-value">{selectedDevices.length}</p>
              </div>
              <div>
                <p className="detail-label">Device Groups</p>
                <p className="detail-value">{selectedGroupsSummary.join(", ") || "Not available"}</p>
              </div>
            </div>
            <p className="field-helper-text">This removes the selected devices from the Partner Center Device Group.</p>
            {selectedGroupsThatMayDisappear.length > 0 ? (
              <p className="field-helper-text">
                Partner Center may remove an empty Device Group after its last device is removed: {selectedGroupsThatMayDisappear.join(", ")}.
              </p>
            ) : null}
          </div>
        </Modal>
      ) : null}
    </div>
  )
}
