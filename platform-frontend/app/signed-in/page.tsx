import { redirect } from "next/navigation"
import RoleRejectedSignOut from "@/components/RoleRejectedSignOut"
import SignInProblemView from "@/components/SignInProblemView"
import { getPlatformApiUrl } from "@/lib/api"
import { safeAuth } from "@/lib/auth"
import { readMe } from "@/lib/internal-api"
import { finishSignIn } from "@/lib/finish-sign-in"
import { hasOnlyKnownRoles } from "@/lib/roles"

export const dynamic = "force-dynamic"

/** Every sign-in ends here: the user record must exist before any other page can load. */
export default async function SignedInPage() {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (session.kind === "customer") redirect("/dashboard")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")

  const result = await finishSignIn(getPlatformApiUrl(), (session as { accessToken?: string }).accessToken)
  if (result.state === "ready" && await readMe().catch(() => null)) redirect("/dashboard")
  if (result.state === "refused") return <><RoleRejectedSignOut /><SignInProblemView title="No access" message={`${result.message} You were signed out.`} /></>

  return <SignInProblemView title="Sign-in not finished" message="STYRIMP could not check your access right now. Try again in a moment." canRetry />
}
