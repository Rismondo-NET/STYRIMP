import { redirect } from "next/navigation"
import RoleRequiredView from "@/components/RoleRequiredView"
import { safeAuth } from "@/lib/auth"
import RoleRejectedSignOut from "@/components/RoleRejectedSignOut"

export const dynamic = "force-dynamic"
export const metadata = { title: "No role assigned" }

export default async function RoleRequiredPage() {
  const session = await safeAuth()

  if (session?.kind === "customer") redirect("/dashboard")
  return <>{session ? <RoleRejectedSignOut /> : null}<RoleRequiredView /></>
}
