import { headers } from "next/headers"
import { redirect } from "next/navigation"
import { safeAuth } from "./auth"
import { loginAddress } from "./sign-in-return"

export async function requirePageSession(side: "admin" | "customer") {
  const session = await safeAuth()
  if (!session) redirect(loginAddress(side, (await headers()).get("x-styrimp-page")))
  return session
}
