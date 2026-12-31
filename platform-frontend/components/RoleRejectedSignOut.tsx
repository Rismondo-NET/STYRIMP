"use client"

import { useEffect } from "react"
import { signOut } from "next-auth/react"
import { registrationDrafts } from "@/lib/registration-drafts"

export default function RoleRejectedSignOut() {
  useEffect(() => {
    registrationDrafts.clear()
    void signOut({ redirect: false, callbackUrl: "/login" })
  }, [])

  return null
}
