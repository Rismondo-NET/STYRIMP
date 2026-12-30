import { useMemo, useState, type ReactNode } from "react"
import { CheckCircle2, ChevronDown, Laptop, MinusCircle } from "lucide-react"
import { CopyValue, InventoryTable, type Column, type InventorySort } from "@/components/inventory/InventoryTable"
import { Match } from "@/components/ui/search"
import { Button } from "@/components/ui/button"
import { buildAutopilotExportCsv } from "@/lib/csv-export"
import { formatDateTime } from "@/lib/datetime"
import { buildFilteredDevices, bySerial, deviceChoices, EMPTY_FILTERS, getRegistrationIdentity, matchesDeviceViewTab, type DeviceViewTab } from "@/lib/device-inventory"
import { sortRows } from "@/lib/inventory-table"
import type { AutopilotDevice, AutopilotDeviceGroup } from "@/types/autopilot"

function downloadDevices(rows: AutopilotDevice[]) {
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

  return device.source === "partner_center" ? "Partner Center" : device.source
}

const defaults = { keys: ["serial", "group", "registration", "assignment"], height: 56, widths: {} }
const initialSort = { key: "uploaded", descending: true }
const categories = { all: "All", assigned: "Assigned", unassigned: "Unassigned" }
const identifiers = { hash: "Hardware hash", product: "Windows product ID", identity: "Hardware hash or product ID", oem: "Serial, manufacturer and model" }
const presence = (present: boolean) => present ? "Present" : "Not available"

const columns: Column<AutopilotDevice>[] = [
  { key: "serial", label: "Serial", width: 238, min: 170, max: 520, text: d => d.serialNumber || "Not available", sort: d => d.serialNumber },
  { key: "group", label: "Device group", width: 148, min: 124, max: 420, text: d => d.deviceGroupName || d.deviceGroupId },
  { key: "registration", label: "Identifier", width: 174, min: 130, max: 340, text: d => getRegistrationIdentity(d).label,
    cell: device => {
      const identity = getRegistrationIdentity(device)
      return <span className={"autopilot-registration-status is-" + identity.tone}><span className="autopilot-status-dot" aria-hidden="true" />{identity.label}</span>
    } },
  { key: "assignment", label: "Assignment", width: 145, min: 130, max: 300,
    text: device => matchesDeviceViewTab(device, "assigned") ? "Assigned" : "Unassigned",
    cell: device => matchesDeviceViewTab(device, "assigned")
      ? <span className="autopilot-registration-status is-good"><CheckCircle2 size={16} />Assigned</span>
      : <span className="autopilot-registration-status is-muted"><MinusCircle size={16} />Unassigned</span> },
  { key: "by", label: "Uploaded by", width: 200, min: 120, max: 400, text: d => d.uploadedBy },
  { key: "uploaded", label: "Uploaded", width: 162, min: 110, max: 320, text: d => formatDateTime(d.uploadedDate), sort: d => Date.parse(d.uploadedDate || "") },
  { key: "manufacturer", label: "Manufacturer", width: 150, min: 120, max: 360, text: d => d.manufacturer },
  { key: "model", label: "Model", width: 168, min: 100, max: 380, text: d => d.model },
  { key: "key", label: "Product key", width: 132, min: 100, max: 300, text: d => presence(d.productKeyPresent) },
  { key: "id", label: "Device ID", width: 230, min: 120, max: 480, text: d => d.id },
  { key: "source", label: "Source", width: 196, min: 110, max: 400, text: describeDeviceSource },
]

export function useDeviceInventory(devices: AutopilotDevice[], selected: Set<string>, partial: boolean) {
  const [filters, setFilters] = useState(EMPTY_FILTERS)
  const [view, setView] = useState<DeviceViewTab>("all")
  const [sort, setSort] = useState(initialSort)
  const ordered = useMemo(() => {
    if (partial) return devices
    const column = columns.find(c => c.key === sort.key)!
    return sortRows(bySerial(devices, sort.descending), column.sort ?? column.text, sort.descending)
  }, [devices, sort, partial])
  const matching = useMemo(() => buildFilteredDevices(ordered, filters), [ordered, filters])
  const rows = matching.filter(device => matchesDeviceViewTab(device, view))
  const selectedRows = ordered.filter(device => selected.has(device.id))
  const counts = Object.fromEntries((Object.keys(categories) as DeviceViewTab[]).map(key =>
    [key, matching.filter(device => matchesDeviceViewTab(device, key)).length]))
  const clear = () => { setFilters(EMPTY_FILTERS); setView("all") }
  return { devices, partial, rows, selectedRows, filters, setFilters, view, setView, counts, clear,
    order: { sort, change: (next: InventorySort = initialSort) => setSort(next) } }
}

type Inventory = ReturnType<typeof useDeviceInventory>

export function DeviceExport({ inventory: { rows, selectedRows } }: { inventory: Inventory }) {
  if (!rows.length && !selectedRows.length) return <Button variant="outline" disabled>Export CSV <ChevronDown aria-hidden="true" /></Button>
  return <details className="license-exports device-exports"
    onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) event.currentTarget.open = false }}
    onKeyDown={event => {
      if (event.key !== "Escape") return
      event.currentTarget.open = false
      event.currentTarget.querySelector("summary")?.focus()
    }}>
    <summary className="ui-button ui-button-outline">Export CSV <ChevronDown aria-hidden="true" /></summary>
    <div>{[rows, selectedRows].map((items, index) => !index || items.length ? <Button key={index} variant="ghost" disabled={!items.length}
      onClick={event => {
        const menu = event.currentTarget.closest("details")!
        menu.open = false
        menu.querySelector("summary")?.focus()
        downloadDevices(items)
      }}>{index ? "Selected" : "Filtered"} devices ({items.length})</Button> : null)}</div>
  </details>
}

function details(device: AutopilotDevice) {
  const fields = [
    ...columns.map(column => ({ label: column.label, value: column.text(device), copy: column.key === "id" || (column.key === "serial" && !!device.serialNumber) })),
    { label: "Hardware hash", value: presence(device.hardwareHashPresent), copy: false },
    ...(device.deviceGroupId !== device.deviceGroupName ? [{ label: "Device group ID", value: device.deviceGroupId, copy: true }] : []),
    { label: "Profile ID", value: device.profileId, copy: true },
    { label: "Policy ID", value: device.policyId, copy: true },
  ]
  return <>{fields.map(({ label, value, copy }) => <div key={label}><span>{label}</span>{value || "Not available"}
    {copy && value && <CopyValue label={label} value={value} />}
  </div>)}
    <p className="field-helper-text">Registration identifies the device in Partner Center. Profile assignment is tracked separately.</p>
  </>
}

export function DeviceInventory({ inventory, selectable, userId, groups, notice, selected, onSelection, actions, move }: {
  inventory: Inventory
  selectable: boolean
  userId: string
  groups: AutopilotDeviceGroup[]
  notice: string | null
  selected: Set<string>
  onSelection: (ids: string[]) => void
  move?: (device: AutopilotDevice) => void
  actions: ReactNode
}) {
  const { devices, rows, selectedRows, view, setView, counts, filters, setFilters, clear, order } = inventory
  const { search } = filters
  // A refresh can drop the last device with the chosen value. The filter keeps its name.
  const filter = (key: keyof typeof filters, label: string, all: string, options: Record<string, string>) => ({
    label, value: filters[key], options: { "": all, ...options, ...(filters[key] && !options[filters[key]] && { [filters[key]]: filters[key] }) },
    change: (value: string) => setFilters(current => ({ ...current, [key]: value })),
  })
  const groupOptions = Object.fromEntries(groups.map(group => [group.deviceGroupId, group.deviceGroupName]))
  return <InventoryTable noun="devices" label="Autopilot devices" storageKey={`styrimp:inventory:devices:${userId}`}
    rows={rows} partial={inventory.partial} order={order} defaults={defaults} columns={columns.map(column => column.key === "group" ? {
      ...column, cell: (device: AutopilotDevice) => <span className="autopilot-group-tag" title={device.deviceGroupId}>
        <Match text={device.deviceGroupName || device.deviceGroupId} query={search} />
      </span>,
    } : column)}
    category={{ label: "Assignment", value: view, initial: "all", options: categories, counts, change: value => setView(value as DeviceViewTab) }}
    filters={[
      filter("deviceGroupId", "Device group", "All groups", groupOptions),
      filter("identifier", "Identifier", "All identifiers", identifiers),
      filter("manufacturer", "Manufacturer", "All manufacturers", deviceChoices(devices, "manufacturer")),
      filter("model", "Model", "All models", deviceChoices(devices, "model")),
    ]}
    search={search} placeholder="Search devices" onSearch={search => setFilters(current => ({ ...current, search }))} clear={clear}
    selectable={selectable} selection={selectable ? { ids: selected, rows: selectedRows, change: onSelection, actions } : undefined}
    identity={device => ({
      icon: <Laptop size={22} aria-hidden="true" />,
      copy: device.serialNumber,
      secondary: <>
        <Match text={device.model || "Model not returned"} query={search} /> · <Match text={device.manufacturer || "Manufacturer not returned"} query={search} />
        {device.snapshotSyncedAt && <small title={describeDeviceSource(device)}>Saved copy</small>}
      </>,
    })}
    details={details}
    actions={move ? (device, close) => <Button disabled={Boolean(device.snapshotSyncedAt)}
      title={device.snapshotSyncedAt ? "Refresh devices to replace the saved copy before moving." : undefined}
      onClick={() => { close(); move(device) }}>Move device</Button> : undefined}
    empty={<div className="empty-panel">
      <p className="empty-panel-title">{devices.length > 0 ? "No devices match this view" : notice ? "No device data available" : "No Autopilot devices"}</p>
      <p className="empty-panel-copy">{devices.length > 0 ? "Clear the filters or choose All devices to see the available devices." : notice ? "Partner Center did not return current devices, and no synced copy is available. Refresh devices later to try again." : "No Partner Center-registered Autopilot devices were found."}</p>
      {devices.length > 0 && <Button variant="outline" onClick={clear}>Clear filters</Button>}
    </div>} />
}
