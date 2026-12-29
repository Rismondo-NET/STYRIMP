import { customerApp } from "@/lib/customer-auth"
import LoginView from "@/components/LoginView"
import { portalMode, safeAuth } from "@/lib/auth"
import { loginErrorMessage } from "@/lib/login-errors"
import { redirect } from "next/navigation"

type PageProps = {
  searchParams?: Promise<{ error?: string }>
}

export default async function LoginPage({ searchParams }: PageProps) {
  const session = await safeAuth()

  // When the last refresh failed the user can still choose to sign in again.
  if (session && session.kind !== "customer" && !(session as { error?: string }).error) {
    redirect("/dashboard")
  }

  const resolvedSearchParams = await searchParams
  const errorCode = resolvedSearchParams?.error || ""
  const errorMessage = loginErrorMessage(errorCode)

  return <LoginView guestOnly={await portalMode() === "customer"} organisation={!!await customerApp()} errorMessage={errorMessage} />
}
