import { notFound } from "next/navigation"
import CustomerAccessView from "@/components/CustomerAccessView"
import LoginView from "@/components/LoginView"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state } = await searchParams
  if (state === "person_suspended" || state === "organisation_suspended" || state === "recovery_hold" || state === "mfa" || state === "pending" || state === "refused" || state === "failed" || state === "consent" || state === "account")
    return <CustomerAccessView preview state={state} account={state === "mfa" || state === "consent" || state === "account" ? undefined :
      { email: "member@example.test", tid: "11111111-2222-3333-4444-555555555555" }} />
  return <LoginView organisation={state !== "off"} preview />
}
