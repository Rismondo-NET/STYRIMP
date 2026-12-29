import { redirect } from "next/navigation"
import LoginView from "@/components/LoginView"
import { safeAuth } from "@/lib/auth"
import { loginErrorMessage } from "@/lib/login-errors"
import { returnAddress } from "@/lib/sign-in-return"

export const metadata = { title: "Partner sign in" }

export default async function StaffLogin({ searchParams }: { searchParams: Promise<{ error?: string; returnTo?: string }> }) {
  const { error, returnTo } = await searchParams
  const target = returnAddress(returnTo, "admin")
  const session = await safeAuth()
  if (!error && session && session.kind !== "customer" && !session.error) {
    redirect(session.user?.roles?.some(role => role.startsWith("Partner.")) && target ? target : "/dashboard")
  }
  return <LoginView staff returnTo={target} errorMessage={loginErrorMessage(error)} />
}
