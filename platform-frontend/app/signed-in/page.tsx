import { redirect } from "next/navigation"
import RoleRejectedSignOut from "@/components/RoleRejectedSignOut"
import SignInProblemView from "@/components/SignInProblemView"
import { getPlatformApiUrl } from "@/lib/api"
import { portalMode, safeAuth } from "@/lib/auth"
import { readMe } from "@/lib/internal-api"
import { finishSignIn } from "@/lib/finish-sign-in"
import { completionAddress, returnAddress, staffLogin } from "@/lib/sign-in-return"
import { hasOnlyKnownRoles } from "@/lib/roles"

export const dynamic = "force-dynamic"
export const metadata = { title: "Sign-in result" }

/** Staff sign-in ends here: the user record must exist before any other page can load. */
export default async function SignedInPage({ searchParams }: { searchParams: Promise<{ staff?: string; returnTo?: string }> }) {
  const { returnTo } = await searchParams
  // The customer host has no staff pages.
  if (await portalMode() === "customer") redirect("/login")
  const session = await safeAuth()
  const login = staffLogin
  if (!session) redirect(login)
  if (session.kind === "customer") redirect("/dashboard")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")

  const synced = session.staffSynced ? await readMe().catch(() => null) : null
  const result = synced ? { state: "ready" as const } : await finishSignIn(getPlatformApiUrl(), session.accessToken)
  if (result.state === "ready") {
    const me = synced ?? await readMe().catch(() => null)
    if (me && !me.customerId && me.roles.some(role => role === "Partner.Admin" || role === "Partner.DeviceOperator"))
      redirect(returnAddress(returnTo, "admin") ?? "/dashboard")
  }
  if (result.state === "refused") return <><RoleRejectedSignOut /><SignInProblemView login={login} title="No access" message={`${result.message} You were signed out.`} /></>

  if (result.state === "busy") return <SignInProblemView title="Sign-in not finished" message={result.message} wait={{ seconds: result.seconds, until: result.until }} retry={completionAddress("admin", returnTo)} />
  return <SignInProblemView title="Sign-in not finished" message="STYRIMP could not check your access right now. Try again in a moment." retry={completionAddress("admin", returnTo)} />
}
