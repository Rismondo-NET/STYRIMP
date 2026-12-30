import { redirect } from "next/navigation"
import LoginView from "@/components/LoginView"
import { readMspApp } from "@/lib/client-secrets/store.mjs"
import { formatTime } from "@/lib/datetime"
import { safeAuth } from "@/lib/auth"
import { loginErrorMessage } from "@/lib/login-errors"
import { returnAddress } from "@/lib/sign-in-return"

export const metadata = { title: "Partner sign in" }

export default async function StaffLogin({ searchParams }: { searchParams: Promise<{ error?: string; returnTo?: string }> }) {
  const { error, returnTo } = await searchParams
  const target = returnAddress(returnTo, "admin")
  const app = await readMspApp().catch(() => null)
  if (!app) return <LoginView staff disabled errorMessage="The staff app cannot be read. Ask the server administrator to restore the credential backup or use client-secrets.sh clear-app AZURE_AD_CLIENT_SECRET over SSH." />
  const session = await safeAuth()
  if (!error && session && session.kind !== "customer" && !session.error) {
    redirect(target ?? "/dashboard")
  }
  return <LoginView staff returnTo={target} notice={app.confirmBy ?
    `A new staff app was activated at ${formatTime(app.activatedAt)}. Unless an administrator signs in by ${formatTime(app.confirmBy)} (Vienna time), STYRIMP returns to the previous app.` : undefined} errorMessage={loginErrorMessage(error, true)} />
}
