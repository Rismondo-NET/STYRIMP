"use client"

import { useState } from "react"
import { UserRound } from "lucide-react"
import SignOutButton from "@/components/SignOutButton"
import ThemeToggle from "@/components/ThemeToggle"

export default function AccountMenu({ name, role, preview, organisation, method }: { method?: string; organisation?: boolean; name: string; role: string; preview: boolean }) {
  const [open, setOpen] = useState(false)
  // The popover attribute brings Escape, closing on an outside click and focus return.
  return <>
    <button type="button" className="topbar-button" popoverTarget="account-menu" aria-controls="account-menu" aria-expanded={open} aria-label={`Account of ${name}, ${role}`}><UserRound aria-hidden="true" /></button>
    <div id="account-menu" className="account-menu" role="group" aria-label="Account" popover="auto" onToggle={event => setOpen(event.newState === "open")}>
      <p className="account-identity"><strong>{name}</strong><span>{role}</span>{method && <span>{method}</span>}</p>
      <ThemeToggle />
      <SignOutButton organisation={organisation} preview={preview} />
    </div>
  </>
}
