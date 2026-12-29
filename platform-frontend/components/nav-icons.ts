import { Activity, ArrowRight, Building2, Cloud, CreditCard, House, KeyRound, Monitor, Settings, ShoppingCart, UsersRound, type LucideIcon } from "lucide-react"
import type { CommandIcon, NavKey } from "@/lib/navigation"

/** One icon per page, used by the sidebar and the search. */
export const navIcons: Record<NavKey, LucideIcon> = { overview: House, licenses: KeyRound, azure: Cloud, devices: Monitor, orders: ShoppingCart, activity: Activity, customers: UsersRound, billing: CreditCard, settings: Settings }
export const commandIcons: Record<CommandIcon, LucideIcon> = { ...navIcons, action: ArrowRight, customer: Building2 }
