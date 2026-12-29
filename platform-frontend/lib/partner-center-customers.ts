export type DiscoveredCustomer = {
  tenantId: string
  name: string | null
  domain: string | null
  relationship: string | null
  customerId: string | null
  status: string | null
  possibleDuplicate: boolean
  duplicateReason: string | null
}

/** A tenant with several partner records lists each relationship. */
export const relationshipsOf = (row: DiscoveredCustomer) => row.relationship?.split(", ") ?? []

export function discoveryView(items: DiscoveredCustomer[], search: string, view: string, status: string, relationship: string) {
  const query = search.trim().toLowerCase()
  const matching = items.filter(row => (!status || row.status === status) && (!relationship || relationshipsOf(row).includes(relationship))
    && [row.name, row.domain, row.tenantId].some(value => value?.toLowerCase().includes(query)))
  const local = matching.filter(row => row.customerId)
  const other = matching.filter(row => !row.customerId)
  const duplicates = matching.filter(row => row.possibleDuplicate)
  const rows = view === "local" ? local : view === "other" ? other : view === "duplicates" ? duplicates : matching
  return {
    counts: { "": matching.length, local: local.length, other: other.length, duplicates: duplicates.length },
    rows: rows.map(row => ({ ...row, id: row.tenantId })),
  }
}
