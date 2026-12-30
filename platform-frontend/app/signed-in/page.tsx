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

/** Every sign-in ends here: the user record must exist before any other page can load. */
export default async function SignedInPage({ searchParams }: { searchParams: Promise<{ staff?: string; returnTo?: string }> }) {
  const { staff: requested, returnTo } = await searchParams
  // The customer host has no staff pages.
  const staff = requested === "1" && await portalMode() !== "customer"
  const session = await safeAuth()
  const login = staff ? staffLogin : "/login"
  if (!session) redirect(login)
  if (session.kind === "customer") redirect("/dashboard")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")

  const result = await finishSignIn(getPlatformApiUrl(), (session as { accessToken?: string }).accessToken)
  if (result.state === "ready") {
    const me = await readMe().catch(() => null)
    if (me) {
      const partner = !me.customerId && me.roles.some(role => role.startsWith("Partner."))
      const target = partner === staff ? returnAddress(returnTo, partner ? "admin" : "customer") : undefined
      redirect(target ?? "/dashboard")
    }
  }
  if (result.state === "refused") return <><RoleRejectedSignOut /><SignInProblemView login={login} title="No access" message={`${result.message} You were signed out.`} /></>

  if (result.state === "busy") return <SignInProblemView title="Sign-in not finished" message={result.message} wait={{ seconds: result.seconds, until: result.until }} retry={completionAddress(staff ? "admin" : "customer", returnTo)} />
  return <SignInProblemView title="Sign-in not finished" message="STYRIMP could not check your access right now. Try again in a moment." retry={completionAddress(staff ? "admin" : "customer", returnTo)} />
}
