"use client"

import { useCustomerAction } from "@/lib/customer-action"
import { registrationDrafts } from "@/lib/registration-drafts"
import { signOut } from "next-auth/react"
import { LogOut } from "lucide-react"
import { Button } from "@/components/ui/button"

export default function SignOutButton({ preview = false, organisation = false }: { organisation?: boolean; preview?: boolean }) {
  const { submit, problem } = useCustomerAction()
  function endSession() {
    if (organisation && !preview) return void submit("signout")
    // Before the redirect, which someone can cancel: the page then stays, without the unsent drafts.
    registrationDrafts.clear()
    if (!preview) void signOut({ callbackUrl: "/login" })
  }
  return <>
    <Button className="portal-signout-button" variant="outline" onClick={endSession}>
      <LogOut aria-hidden="true" />
      Sign out
    </Button>
    {problem && <p role="alert">{problem}</p>}
  </>
}
