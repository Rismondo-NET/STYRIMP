import { useState, type ReactNode } from "react"
import { Layers } from "lucide-react"
import { InventoryTable, type Column } from "@/components/inventory/InventoryTable"
import { formatDate } from "@/lib/datetime"
import type { AutopilotDeviceGroup } from "@/types/autopilot"

type Group = AutopilotDeviceGroup & { id: string }

export function DeviceGroups({ groups, userId, actions }: {
  groups: AutopilotDeviceGroup[]
  userId: string
  actions?: (group: Group) => ReactNode
}) {
  const [search, setSearch] = useState("")
  const rows = groups.filter(group => group.deviceGroupName.toLowerCase().includes(search.trim().toLowerCase()))
    .map(group => ({ ...group, id: group.deviceGroupId }))
  const columns: Column<Group>[] = [
    { key: "name", label: "Device group", width: 280, min: 160, max: 520, text: group => group.deviceGroupName },
    { key: "count", label: "Devices", width: 140, min: 90, max: 220, text: group => String(group.deviceCount), sort: group => group.deviceCount },
    { key: "created", label: "Created", width: 170, min: 120, max: 280, text: group => formatDate(group.createdAt), sort: group => group.createdAt },
  ]
  if (actions) columns.push({ key: "actions", label: "Actions", width: 180, min: 150, max: 360, sortable: false, text: () => "", cell: actions })
  return <InventoryTable selectable={false} noun="device groups" label="Device groups" storageKey={"styrimp:inventory:groups:" + userId}
    rows={rows} columns={columns} defaults={{ keys: columns.map(column => column.key), widths: {}, height: 56 }}
    category={{ label: "Device groups", initial: "all", value: "all", options: { all: "All groups" }, counts: { all: groups.length }, change: () => {} }}
    filters={[]} search={search} placeholder="Search groups" onSearch={setSearch} clear={() => setSearch("")}
    identity={() => ({ icon: <Layers size={20} />, secondary: null })}
    details={group => <p>{group.deviceCount} devices · Created {formatDate(group.createdAt)}</p>}
    empty={<div className="empty-panel">No device groups match. Clear the search to see all groups.</div>} />
}
