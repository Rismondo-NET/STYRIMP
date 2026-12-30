import ModuleAccessHint from "@/components/ModuleAccessHint"
import PortalShell from "@/components/PortalShell"
import AutopilotDevicesPage from "@/components/AutopilotDevicesPage"
import { portalAccess } from "@/lib/internal-api"
import { customerCanView, outsideRole } from "@/lib/roles"
import { loadModuleAccess } from "@/lib/overview-loader"
import { redirect } from "next/navigation"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Devices" }

export default async function CustomerAutopilotDevicesPage() {
  const { me, roles: sessionRoles } = await portalAccess()
  const access = await loadModuleAccess()

  if (!me.customerId) {
    if (sessionRoles.some((role) => role.startsWith("Partner."))) {
      redirect(`${ADMIN_PREFIX}/devices/autopilot`)
    }

    redirect("/dashboard")
  }

  const inRole = customerCanView(me.roles, "devices")
  const open = inRole && access.autopilotEnabled !== false

  return (
    <PortalShell
      variant="customer"
      active="devices"
      me={me}
      licensesEnabled={access.licensesEnabled}
      azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled} pricesEnabled={access.pricesEnabled} changesEnabled={access.changesEnabled}
      autopilotEnabled={access.autopilotEnabled}
      title={open ? undefined : "Autopilot devices"}
    >
      {open ? <AutopilotDevicesPage key={me.customerId} mode="customer" me={me} customerId={me.customerId} />
        : <div className="empty-panel"><p className="empty-panel-title">{inRole ? "Autopilot is not enabled" : "Devices are not available"}</p><p className="empty-panel-copy">{inRole ? <ModuleAccessHint roles={me.roles} /> : outsideRole}</p></div>}
    </PortalShell>
  )
}
