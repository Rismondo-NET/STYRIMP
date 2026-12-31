"use client"

import { useCustomerAction } from "@/lib/customer-action"
import { signOut } from "next-auth/react"
import { LogOut } from "lucide-react"
import { Button } from "@/components/ui/button"

export default function SignOutButton({ preview = false, organisation = false }: { organisation?: boolean; preview?: boolean }) {
  const { submit, problem } = useCustomerAction()
  function endSession() {
    window.dispatchEvent(new Event("styrimp:signing-out"))
    if (preview) return
    if (organisation) void submit("signout")
    else void signOut({ callbackUrl: "/login" })
  }
  return <>
    <Button className="portal-signout-button" variant="outline" onClick={endSession}>
      <LogOut aria-hidden="true" />
      Sign out
    </Button>
    {problem && <p role="alert">{problem}</p>}
  </>
}
