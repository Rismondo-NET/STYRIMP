import { buildLinks } from "@/lib/navigation"
import { canManagePortalModules } from "@/lib/roles"

export default function ModuleAccessHint({ roles }: { roles: readonly string[] }) {
  return canManagePortalModules(roles)
    ? <a className="summary-link" href={buildLinks({ variant: "customer", roles }).settings}>Check Portal modules</a>
    : <>Ask your organisation’s administrator about portal access.</>
}
