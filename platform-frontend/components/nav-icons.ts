import { FileText, History, ArrowRight, Building2, Cloud, ClipboardList, CreditCard, LayoutDashboard, KeyRound, Monitor, Settings, ShoppingCart, UsersRound, type LucideIcon } from "lucide-react"
import type { CommandIcon, NavKey } from "@/lib/navigation"

/** One icon per page, used by the sidebar and the search. */
export const navIcons: Record<NavKey, LucideIcon> = { overview: LayoutDashboard, licenses: KeyRound, azure: Cloud, devices: Monitor, orders: ShoppingCart, changes: ClipboardList, quotations: FileText, activity: History, customers: UsersRound, billing: CreditCard, settings: Settings }
export const commandIcons: Record<CommandIcon, LucideIcon> = { ...navIcons, action: ArrowRight, customer: Building2 }
