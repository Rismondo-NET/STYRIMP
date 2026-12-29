import LoginView from "@/components/LoginView"
import { safeAuth } from "@/lib/auth"
import { redirect } from "next/navigation"

const errorMessages: Record<string, string> = {
  Configuration: "Authentication is not configured correctly yet. Check the environment variables and try again.",
  AccessDenied: "Microsoft sign-in was denied. Please try again or contact support.",
  Verification: "The session could not be verified. Please sign in again.",
}

type PageProps = {
  searchParams?: Promise<{ error?: string }>
}

export default async function LoginPage({ searchParams }: PageProps) {
  const session = await safeAuth()

  // When the last refresh failed the user can still choose to sign in again.
  if (session && !(session as { error?: string }).error) {
    redirect("/dashboard")
  }

  const resolvedSearchParams = await searchParams
  const errorCode = resolvedSearchParams?.error || ""
  const errorMessage = errorMessages[errorCode] ?? null

  return <LoginView errorMessage={errorMessage} />
}
