import { safeAuth } from "@/lib/auth"
import { redirect } from "next/navigation"

export default async function Home() {
  const session = await safeAuth()
  redirect(session ? "/dashboard" : "/login")
}
