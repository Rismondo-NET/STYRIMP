"use client"

import { signOut } from "next-auth/react"
import { LogOut } from "lucide-react"
import { Button } from "@/components/ui/button"

export default function SignOutButton({ preview = false }: { preview?: boolean }) {
  return (
    <Button className="portal-signout-button" variant="outline" onClick={() => { if (!preview) signOut({ callbackUrl: "/login" }) }}>
      <LogOut aria-hidden="true" />
      Sign out
    </Button>
  )
}
