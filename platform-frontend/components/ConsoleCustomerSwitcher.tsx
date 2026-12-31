"use client"

import { useTransition } from "react"
import { usePathname, useRouter, useSearchParams } from "next/navigation"
import CustomerSwitcher from "@/components/CustomerSwitcher"
import { requestLeave } from "@/lib/leave"
import { useAnyBusy } from "@/lib/busy"
import { everyCustomer } from "@/lib/customer-selection"
import { switchedAddress, type SwitcherCustomer } from "@/lib/customer-switcher"

/** The one place to change the customer. It stays on the page that is open. */
export default function ConsoleCustomerSwitcher({ customers, customerId, allCustomers, unavailable, billing, hasCustomers, preview }: { hasCustomers: boolean; preview: boolean; billing?: boolean; customers: readonly SwitcherCustomer[]; customerId: string | null; allCustomers?: boolean; unavailable?: boolean }) {
  const router = useRouter()
  const pathname = usePathname()
  const params = useSearchParams()
  const busy = useAnyBusy()
  const [pending, startTransition] = useTransition()
  const open = (id: string) => requestLeave(() => {
    startTransition(() => router.push(switchedAddress(pathname, params, id), { scroll: false }))
  })
  // Billed cost shows one customer, the rest of these tabs show all of them.
  const billedCost = params.get("tab") === "invoices" && params.get("view") === "history"
  if (billing && params.get("tab") === "recurring-sales") return <>Billing · All customers with licenses</>
  if (billing && !billedCost && ["usage", "invoices"].includes(params.get("tab") ?? "")) return <>MSP settings · All customers</>
  if (!hasCustomers) return <>{unavailable ? "Customer unavailable" : "Partner console"}</>
  return <CustomerSwitcher preview={preview} customers={customers} customerId={customerId} unavailable={unavailable} disabled={busy || pending} onSelect={open}
    onSelectAll={allCustomers ? () => open(everyCustomer) : undefined} />
}
