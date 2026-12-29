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
