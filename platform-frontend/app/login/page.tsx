import { customerApp } from "@/lib/customer-auth"
import LoginView from "@/components/LoginView"
import { portalMode, safeAuth } from "@/lib/auth"
import { loginErrorMessage } from "@/lib/login-errors"
import { returnAddress } from "@/lib/sign-in-return"
import { redirect } from "next/navigation"

export const metadata = { title: "Sign in" }

type PageProps = {
  searchParams?: Promise<{ error?: string; returnTo?: string }>
}

export default async function LoginPage({ searchParams }: PageProps) {
  const session = await safeAuth()
  const resolvedSearchParams = await searchParams
  const target = returnAddress(resolvedSearchParams?.returnTo, "customer")

  // When the last refresh failed the user can still choose to sign in again.
  if (!resolvedSearchParams?.error && session && session.kind !== "customer" && !session.error) {
    redirect(target && !session.user?.roles?.some(role => role.startsWith("Partner.")) ? target : "/dashboard")
  }

  const errorCode = resolvedSearchParams?.error || ""
  const errorMessage = loginErrorMessage(errorCode)

  return <LoginView returnTo={target} guestOnly={await portalMode() === "customer"} organisation={!!await customerApp()} errorMessage={errorMessage} />
}
