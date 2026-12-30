"use client"

import InventoryUpdate from "@/components/InventoryUpdate"
import { useCallback, useEffect, useMemo, useRef, useState } from "react"
import { AutopilotOperations, MoveDevicesDialog } from "@/components/AutopilotOperations"
import Modal from "@/components/ui/modal"
import { usePathname, useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import { DeviceExport, DeviceInventory, useDeviceInventory } from "@/components/devices/DeviceInventory"
import { keepInAddress } from "@/lib/address"
import { useRetryWait } from "@/components/useRetryWait"
import { useBusy } from "@/lib/busy"
import { Skeleton } from "@/components/ui/skeleton"
import { Activity, Laptop, PlusCircle, RefreshCw, TriangleAlert, ArrowLeftRight, Layers, Trash2, type LucideIcon } from "lucide-react"
import type {
  ApiErrorResponse,
  AutopilotCapabilitiesResponse,
  AutopilotDevice,
  AutopilotDeviceGroup,
  AutopilotDeviceGroupsResponse,
  AutopilotRenameDeviceGroupPreflightResponse,
  AutopilotDevicesResponse,
  AutopilotDeviceGroupTransitionResponse,
} from "@/types/autopilot"
import { formatDateTime } from "@/lib/datetime"
import { removeDevices, unknownRemoval, unknownWrite } from "@/lib/autopilot-operations"
import { canChangeDevices } from "@/lib/navigation"
import { DeviceGroups } from "@/components/devices/DeviceGroups"
import { Registration, NEW_GROUP, type Launcher } from "@/components/devices/Registration"
import { AutopilotDataRequests, collectAutopilotDevicePages, type AutopilotDeviceProgress } from "@/lib/autopilot-data"
import type { MeResponse } from "@/types/modules"

type AutopilotDevicesPageProps = {
  mode: "customer" | "admin"
  customerName?: string
  me: MeResponse
  request?: typeof fetch
  customerId: string
}

type ActionNotice = {
  tone: "info" | "success" | "error"
  title: string
  message: string
  details?: string[]
}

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

function normalizeText(value: string | null | undefined) {
  return (value || "").trim().toLowerCase()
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

const DeviceGroupIcon = createInlineIcon(Layers)
const MoveIcon = createInlineIcon(ArrowLeftRight)
const TrashIcon = createInlineIcon(Trash2)
export default function AutopilotDevicesPage(props: AutopilotDevicesPageProps) {
  return <CustomerDevices key={props.customerId} {...props} />
}

function CustomerDevices({ mode, me, customerName, customerId: selectedCustomerId, request = fetch }: AutopilotDevicesPageProps) {
  const searchParams = useSearchParams()
  const pathname = usePathname()
  const wait = useRetryWait()
  const note = wait.note
  // Partner Center asks to wait: the retry buttons stay locked until then.
  const requestData = useCallback(async (...args: Parameters<typeof fetch>) => {
    const response = await request(...args)
    note(response)
    return response
  }, [request, note])
  const [dataRequests] = useState(() => new AutopilotDataRequests())
  const [capabilities, setCapabilities] = useState<AutopilotCapabilitiesResponse | null>(null)
  const [deviceGroups, setDeviceGroups] = useState<AutopilotDeviceGroup[]>([])
  const [completeDevices, setDevices] = useState<AutopilotDevice[]>([])
  const [partial, setPartial] = useState<AutopilotDeviceProgress>()
  const devices = partial?.items ?? completeDevices
  const [isLoading, setIsLoading] = useState(true)
  const [isRefreshing, setIsRefreshing] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [devicesError, setDevicesError] = useState<string | null>(null)
  const [savedCopy, setSavedCopy] = useState<{ id: string; at: string | null } | null>(null)
  const [devicesNotice, setDevicesNotice] = useState<string | null>(null)
  const [lastRefreshedAt, setLastRefreshedAt] = useState<string | null>(null)
  const [selectedIds, setSelectedIds] = useState<string[]>([])
  const [workspaceView, setWorkspaceView] = useState<"devices" | "groups" | "operations">(() => {
    const tab = searchParams.get("tab")
    return tab === "groups" || (tab === "operations" && canChangeDevices(me.roles)) ? tab : "devices"
  })
  const [actionNotice, setActionNotice] = useState<ActionNotice | null>(null)
  const registration = useRef<Launcher>(null)
  const [savedDraft, setSavedDraft] = useState({ owner: "", label: "" })
  const owner = selectedCustomerId + ":" + me.userId
  const draft = savedDraft.owner === owner ? savedDraft.label : ""
  const [isRemoveModalOpen, setIsRemoveModalOpen] = useState(false)
  const [moveDevices, setMoveDevices] = useState<AutopilotDevice[] | null>(null)
  const [isRenameModalOpen, setIsRenameModalOpen] = useState(false)
  const [operationRefresh, setOperationRefresh] = useState(0)
  const [operationId, setOperationId] = useState(() => {
    const id = searchParams.get("operationId") ?? ""
    return /^[a-zA-Z0-9-]+$/.test(id) ? id : ""
  })
  const [renameDeviceGroupId, setRenameDeviceGroupId] = useState("")
  const [renameSourceDeviceGroup, setRenameSourceDeviceGroup] = useState<AutopilotDeviceGroup | null>(null)
  const [renamePreflight, setRenamePreflight] = useState<AutopilotRenameDeviceGroupPreflightResponse | null>(null)
  const [isCheckingRenamePreflight, setIsCheckingRenamePreflight] = useState(false)
  const [refreshRequired, setRefreshRequired] = useState(false)
  const [isSubmittingRemove, setIsSubmittingRemove] = useState(false)
  const [isSubmittingRename, setIsSubmittingRename] = useState(false)
  const selectedIdSet = useMemo(() => new Set(selectedIds), [selectedIds])

  const sortedDeviceGroups = useMemo(
    () => [...deviceGroups].sort((left, right) => left.deviceGroupName.localeCompare(right.deviceGroupName)),
    [deviceGroups],
  )

  const selectedDevices = useMemo(
    () => devices.filter((device) => selectedIdSet.has(device.id)),
    [devices, selectedIdSet],
  )

  const inventory = useDeviceInventory(devices, selectedIdSet, Boolean(partial))

  const fetchDevices = useCallback((basePath: string, signal: AbortSignal,
    publish?: (page: AutopilotDeviceProgress) => void) =>
    collectAutopilotDevicePages(async (cursor) => {
      const params = new URLSearchParams({ limit: "200" })
      if (cursor) params.set("cursor", cursor)
      const response = await requestData(`${basePath}/devices?${params.toString()}`, {
        cache: "no-store",
        signal,
      })
      const payload = await readJson<AutopilotDevicesResponse | ApiErrorResponse>(response)
      if (response.status === 401 || response.status === 403) {
        throw new DOMException("You no longer have access to these devices. Sign in again or contact your administrator.", "NotAllowedError")
      }
      if (!response.ok) {
        const message = getApiErrorMessage(payload, "Could not load Autopilot devices right now. Please try again.")
        throw Object.assign(new Error(message), { code: isApiError(payload) ? payload.error?.code : undefined })
      }
      return payload as AutopilotDevicesResponse
    }, { signal, publish }), [requestData])

  const showDevices = useCallback((id: string, list: Awaited<ReturnType<typeof collectAutopilotDevicePages>>) => {
    const groups = list.unavailableDeviceGroups
    setPartial(undefined)
    setDevices(list.items)
    if (!groups.length) {
      const loaded = new Set(list.items.map(device => device.id))
      setSelectedIds(current => current.filter(id => loaded.has(id)))
    }
    setDevicesNotice(groups.length ? list.message : null)
    setSavedCopy(groups.length ? { id, at: groups.flatMap(group => group.snapshotSyncedAt ? [group.snapshotSyncedAt] : []).sort()[0] ?? null } : null)
  }, [])

  const loadData = useCallback(async (customerId: string, retryDevices = false) => {
    const basePath = buildBasePath(mode, customerId)
    const request = dataRequests.start(customerId)
    const signal = request.controller.signal

    // Devices and groups can arrive in either order. Never prune the selection
    // against a partial page, or keep rows after an access denial.
    async function loadDevices() {
      let hasPartial = retryDevices
      try {
        const list = await fetchDevices(basePath, signal, retryDevices ? undefined : page => {
          if (!dataRequests.isCurrent(request)) return
          hasPartial = true
          setPartial(page)
          setSavedCopy(null)
          setDevicesNotice(page.unavailableDeviceGroups.length ? page.message : null)
        })
        if (!dataRequests.isCurrent(request)) return
        showDevices(customerId, list)
        return !list.unavailableDeviceGroups.length
      } catch (reason) {
        if (!dataRequests.isCurrent(request)) return
        if (!hasPartial || (reason instanceof DOMException && reason.name === "NotAllowedError")) {
          setPartial(undefined)
          setDevices([])
          setDevicesNotice(null)
          setSavedCopy(null)
        }
        setDevicesError(reason instanceof Error ? reason.message : "Could not load Autopilot devices right now. Please try again.")
      }
    }

    async function loadGroups() {
      const [capabilitiesResponse, deviceGroupsResponse] = await Promise.all([
        requestData(`${basePath}/capabilities`, { cache: "no-store", signal }),
        requestData(`${basePath}/device-groups`, { cache: "no-store", signal }),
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
    }

    try {
      const [complete] = await Promise.all([loadDevices(), retryDevices ? undefined : loadGroups()])
      if (!dataRequests.isCurrent(request)) return
      if (complete !== undefined) setLastRefreshedAt(new Date().toISOString())
      if (complete) {
        setRefreshRequired(false)
        setActionNotice(current => current?.message === unknownWrite || current?.message === unknownRemoval
          ? { ...current, message: `Device list refreshed. Check ${current.message === unknownRemoval ? "Activity" : "Operations"} before trying again.` } : current)
        return true
      }
    } catch (loadError) {
      if (!dataRequests.isCurrent(request)) return
      setCapabilities(null)
      setDeviceGroups([])
      setPartial(undefined)
      setDevices([])
      setDevicesNotice(null)
      setSavedCopy(null)
      setError(loadError instanceof Error ? loadError.message : "Could not load Autopilot devices right now. Please try again.")
      setIsLoading(false)
      setIsRefreshing(false)
      dataRequests.cancel()
    } finally {
      if (dataRequests.isCurrent(request)) {
        setIsLoading(false)
        setIsRefreshing(false)
      }
    }
  }, [dataRequests, fetchDevices, mode, requestData, showDevices])

  useEffect(() => {
    // Skip the first request if this customer unmounts before work starts.
    let active = true
    queueMicrotask(() => { if (active) void loadData(selectedCustomerId) })
    return () => { active = false; dataRequests.cancel() }
  }, [dataRequests, loadData, selectedCustomerId])

  async function reloadSavedDevices() {
    // A background check must not cancel an operator's refresh or clear a selection on failure.
    if (isLoading || isRefreshing || partial) return
    const request = dataRequests.start(selectedCustomerId)
    try {
      const list = await fetchDevices(buildBasePath(mode, selectedCustomerId), request.controller.signal)
      if (!dataRequests.isCurrent(request)) return
      showDevices(selectedCustomerId, list)
      setLastRefreshedAt(new Date().toISOString())
    } catch {
      if (dataRequests.isCurrent(request)) setDevicesNotice("Could not reload devices. The previous list is still shown.")
    }
  }

  async function refreshCurrentCustomer(retryDevices = false) {
    if (!selectedCustomerId) {
      return
    }
    // The stored list stays on the page until Partner Center may be asked again.
    if (wait.isWaiting()) return

    setIsRefreshing(true)
    setError(null)
    setDevicesError(null)
    return loadData(selectedCustomerId, retryDevices)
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

  function showOperation(id: string, clearSelection = true) {
    setActionNotice(null)
    setMoveDevices(null)
    if (clearSelection) setSelectedIds([])
    setOperationId(id)
    keepInAddress({ tab: "operations", operationId: id })
    setWorkspaceView("operations")
    window.requestAnimationFrame(() => {
      if (!document.querySelector("dialog[open]")) document.getElementById("autopilot-tab-operations")?.focus()
    })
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
      else if (removed.size) {
        // Without a new list the removed devices would still look available.
        if (wait.isWaiting()) setRefreshRequired(true)
        else await refreshCurrentCustomer()
      }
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

  // While the next customer loads, this page still belongs to the previous one.
  useBusy(isSubmittingRemove || isSubmittingRename)
  const canUseOperations = canChangeDevices(me.roles)
  const canWriteDevices = canUseOperations && !refreshRequired && !isRefreshing && !isLoading && !partial
  const canStartUpload = canWriteDevices && (sortedDeviceGroups.length > 0 || Boolean(capabilities?.canCreateDeviceGroup && !error && !isLoading))
  const tabs = (["devices", "groups", "operations"] as const).filter((tab) => tab !== "operations" || canUseOperations)
  function changeView(view: typeof workspaceView) {
    if (workspaceView === "operations" && view !== "operations") void refreshCurrentCustomer()
    if (view === "operations") setOperationId("")
    setWorkspaceView(view)
    keepInAddress({ tab: view === "devices" ? "" : view, operationId: "" })
  }

  useEffect(() => {
    if (searchParams.get("upload") !== "single" || isLoading) return
    // A partner link has to name the customer that receives the device.
    if (mode === "admin" && !searchParams.get("customerId")) return
    if (!canWriteDevices || !capabilities?.canUploadToExistingDeviceGroup || !sortedDeviceGroups.length) return
    const frame = window.requestAnimationFrame(() => {
      registration.current?.open()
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
            {partial ? <span><b>{partial.received}</b> of {partial.totalCount} rows loaded</span>
              : isLoading ? <span>Loading devices...</span> : <>
                <span><b>{devicesError || error ? "Unavailable" : devices.length}</b> devices</span>
                <span><b>{error ? "Unavailable" : deviceGroups.length}</b> {deviceGroups.length === 1 ? "device group" : "device groups"}</span>
                <span><b>{devicesError || error ? "Unavailable" : assignedCount}</b> assigned</span>
              </>}
            <span>Last refresh {formatDateTime(lastRefreshedAt, "Not refreshed yet")}
              {savedCopy?.id === selectedCustomerId && <InventoryUpdate customerId={selectedCustomerId} area="devices" admin={mode === "admin"} at={savedCopy.at} reload={reloadSavedDevices} />}</span>
          </div>
        </div>
        <div className="autopilot-page-actions">
          {workspaceView === "devices" && (partial || isRefreshing ? <Button variant="outline" disabled>Export CSV</Button> : <DeviceExport inventory={inventory} />)}
          {workspaceView === "operations" ? <Button variant="outline" onClick={() => setOperationRefresh(value => value + 1)}><RefreshCw aria-hidden="true" />Refresh results</Button> : <Button variant="outline" onClick={() => void refreshCurrentCustomer()} disabled={isLoading || isRefreshing || !selectedCustomerId || wait.waiting}><RefreshCw aria-hidden="true" />{isRefreshing ? "Refreshing devices..." : wait.waiting ? wait.label : "Refresh devices"}</Button>}
          {workspaceView !== "operations" && canUseOperations && (draft || capabilities?.canUploadToExistingDeviceGroup || capabilities?.canCreateDeviceGroup) ?
            <Button onClick={() => registration.current?.open()} disabled={!draft && !canStartUpload}>
              <PlusCircle aria-hidden="true" />{draft ? "Resume draft · " + draft : "Register devices"}
            </Button> : null}
        </div>
      </header>
      {capabilities && !capabilities.canUploadToExistingDeviceGroup && !capabilities.canCreateDeviceGroup && !capabilities.canRemoveDevices ? <p className="notice-banner notice-banner-info" role="status">Registering and removing devices is turned off in this installation. Devices can only be viewed.</p> : null}
      {canUseOperations && capabilities?.canUploadToExistingDeviceGroup && !capabilities.canCreateDeviceGroup && !deviceGroups.length && !isLoading && !isRefreshing &&
        <p className="notice-banner notice-banner-info">No device group is available. Ask a partner administrator to create one.</p>}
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
        <button type="button" id="autopilot-tab-devices" role="tab" aria-controls="autopilot-panel-devices" tabIndex={workspaceView === "devices" ? 0 : -1} aria-selected={workspaceView === "devices"} className={workspaceView === "devices" ? "is-active" : ""} onClick={() => changeView("devices")}><Laptop size={16} aria-hidden="true" />Devices</button>
        <button type="button" id="autopilot-tab-groups" role="tab" aria-controls="autopilot-panel-groups" tabIndex={workspaceView === "groups" ? 0 : -1} aria-selected={workspaceView === "groups"} className={workspaceView === "groups" ? "is-active" : ""} onClick={() => changeView("groups")}><Layers size={16} aria-hidden="true" />Device groups</button>
        {canUseOperations ? <button type="button" id="autopilot-tab-operations" role="tab" aria-controls="autopilot-panel-operations"
          tabIndex={workspaceView === "operations" ? 0 : -1} aria-selected={workspaceView === "operations"}
          className={workspaceView === "operations" ? "is-active" : ""} onClick={() => changeView("operations")}><Activity size={16} aria-hidden="true" />Operations</button> : null}
      </div>

      {workspaceView === "operations" && canUseOperations ?
        <AutopilotOperations key={selectedCustomerId + operationId} basePath={buildBasePath(mode, selectedCustomerId)}
          groups={new Map(sortedDeviceGroups.map(group => [group.deviceGroupId, group.deviceGroupName]))}
          request={requestData} initialId={operationId} refresh={operationRefresh} reload={() => setOperationRefresh(value => value + 1)} userId={me.userId} viewDevices={() => changeView("devices")} /> :
        workspaceView === "devices" ? <div id="autopilot-panel-devices" className="autopilot-table-region" role="tabpanel" aria-labelledby="autopilot-tab-devices">
        {devicesNotice && !error ? <div className="notice-banner notice-banner-warning" role="status"><TriangleAlert aria-hidden="true" /><p>{devicesNotice}</p></div> : null}
        {partial && <div className={"notice-banner " + (devicesError ? "notice-banner-warning" : "notice-banner-info")} role={devicesError ? "alert" : "status"}>
          <p>{devicesError || "Loading more devices..."} Search, filters and counts apply to loaded devices. Sorting applies when loading finishes.
            {canUseOperations ? " Selection and export are available when loading finishes." : " Export is available when loading finishes."}</p>
          {devicesError && <Button variant="outline" disabled={isLoading || isRefreshing || wait.waiting} onClick={() => {
            document.getElementById("autopilot-tab-devices")?.focus({ preventScroll: true })
            void refreshCurrentCustomer(true)
          }}>{wait.waiting ? wait.label : "Refresh devices"}</Button>}
        </div>}
        {error || (devicesError && !partial) ? <div className="empty-panel"><p className="empty-panel-title">Could not load Autopilot devices</p><p className="empty-panel-copy">{error || devicesError}</p><Button variant="outline" onClick={() => void refreshCurrentCustomer()} disabled={!selectedCustomerId || isRefreshing || wait.waiting}>{wait.waiting ? wait.label : "Retry devices"}</Button></div> :
          isLoading && !devices.length ? <TableSkeleton /> :
          <DeviceInventory selectable={canUseOperations && !partial} userId={me.userId} inventory={inventory} groups={sortedDeviceGroups} notice={devicesNotice}
            move={capabilities?.canMoveDevicesBetweenGroups && canWriteDevices ? device => {
              setMoveDevices([device])
            } : undefined}
            selected={selectedIdSet} onSelection={setSelectedIds} actions={<>
              {capabilities?.canRemoveDevices ? <Button variant="outline" size="sm" onClick={() => setIsRemoveModalOpen(true)} disabled={!canWriteDevices}><TrashIcon />Remove selected</Button> : null}
              {capabilities?.canMoveDevicesBetweenGroups ? <>
                <Button variant="outline" size="sm" onClick={() => setMoveDevices(selectedDevices)}
                  disabled={!canWriteDevices || selectedDevices.length > 100 || selectedDevices.some((device) => device.snapshotSyncedAt)}>
                  <MoveIcon />Move selected
                </Button>
                {!canWriteDevices ? <span>Refresh devices before making changes.</span> : selectedDevices.length > 100 ? <span>Select up to 100 devices to move.</span> :
                  selectedDevices.some((device) => device.snapshotSyncedAt) ? <span>Refresh devices to replace saved copies before moving.</span> : null}
              </> : null}
            </>} />}
      </div> : <div id="autopilot-panel-groups" className="autopilot-groups-region" role="tabpanel" aria-labelledby="autopilot-tab-groups">
        <div className="autopilot-groups-heading">{canUseOperations && capabilities?.canCreateDeviceGroup ? <Button variant="outline" onClick={() => registration.current?.open(NEW_GROUP)} disabled={!canStartUpload}><DeviceGroupIcon />Create device group</Button> : null}</div>
        {error ? <div className="empty-panel"><p className="empty-panel-title">Could not load Device Groups</p><p className="empty-panel-copy">{error}</p><Button variant="outline" onClick={() => void refreshCurrentCustomer()} disabled={!selectedCustomerId || isRefreshing || wait.waiting}>{wait.waiting ? wait.label : "Retry Device Groups"}</Button></div> : isLoading && !capabilities ? <TableSkeleton /> : sortedDeviceGroups.length === 0 ? <div className="empty-panel"><p className="empty-panel-title">No device groups</p><p className="empty-panel-copy">{canUseOperations && capabilities?.canCreateDeviceGroup ? "Create a device group with at least one valid device to start registering devices." : "Partner Center has no device groups for this customer."}</p></div> :
          <DeviceGroups userId={me.userId} groups={sortedDeviceGroups} actions={canUseOperations && (capabilities?.canUploadToExistingDeviceGroup || capabilities?.canRenameDeviceGroup) ?
            group => <div className="autopilot-group-actions">
              {capabilities.canUploadToExistingDeviceGroup && <Button variant="outline" size="sm" onClick={() => registration.current?.open(group.deviceGroupId)} disabled={!canWriteDevices}>Add devices</Button>}
              {capabilities.canRenameDeviceGroup && <Button variant="ghost" size="sm" onClick={() => openRenameModal(group)} disabled title="Renaming device groups is not enabled in this release.">Rename group</Button>}
            </div> : undefined} />}
        {devicesError ? <div className="notice-banner notice-banner-warning" role="status"><TriangleAlert aria-hidden="true" /><p>{devicesError}</p></div> : null}
      </div>}

      {canUseOperations && <Registration key={owner} ref={registration} customer={customerName ?? me.customer?.name}
        groups={sortedDeviceGroups} enabled={canStartUpload} loading={isLoading || isRefreshing} create={Boolean(capabilities?.canCreateDeviceGroup)}
        upload={Boolean(capabilities?.canUploadToExistingDeviceGroup)} request={requestData} base={buildBasePath(mode, selectedCustomerId)}
        uncertain={() => {
          setRefreshRequired(true)
          setActionNotice({ tone: "error", title: "Registration not confirmed", message: unknownWrite })
        }}
        operations={id => showOperation(id, false)} refresh={refreshCurrentCustomer} resume={label => setSavedDraft({ owner, label })} />}

      {moveDevices && canWriteDevices && capabilities?.canMoveDevicesBetweenGroups ? (
        <MoveDevicesDialog key={selectedCustomerId} basePath={buildBasePath(mode, selectedCustomerId)}
          request={requestData} devices={moveDevices} groups={sortedDeviceGroups}
          onClose={uncertain => {
            setMoveDevices(null)
            if (uncertain) {
              setRefreshRequired(true)
              setActionNotice({ tone: "error", title: "Check Operations and Partner Center before moving again", message: unknownWrite })
            }
          }} onStarted={showOperation} />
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
