import { UserRound } from "lucide-react"
import SignOutButton from "@/components/SignOutButton"
import ThemeToggle from "@/components/ThemeToggle"

export default function AccountMenu({ name, role, preview, organisation }: { organisation?: boolean; name: string; role: string; preview: boolean }) {
  // The popover attribute brings Escape, closing on an outside click and focus return.
  return <>
    <button type="button" className="topbar-button" popoverTarget="account-menu" aria-label={`Account of ${name}, ${role}`}><UserRound aria-hidden="true" /></button>
    <div id="account-menu" className="account-menu" popover="auto">
      <p className="account-identity"><strong>{name}</strong><span>{role} · Microsoft Entra</span></p>
      <ThemeToggle />
      <SignOutButton organisation={organisation} preview={preview} />
    </div>
  </>
}
