import RoleRequiredView from "@/components/RoleRequiredView"
import { safeAuth } from "@/lib/auth"
import RoleRejectedSignOut from "@/components/RoleRejectedSignOut"

export const dynamic = "force-dynamic"

export default async function RoleRequiredPage() {
  const session = await safeAuth()

  return <>{session ? <RoleRejectedSignOut /> : null}<RoleRequiredView /></>
}
