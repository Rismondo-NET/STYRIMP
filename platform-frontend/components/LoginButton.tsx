"use client"

import { useCustomerAction } from "@/lib/customer-action"
import { completionAddress, staffLogin } from "@/lib/sign-in-return"
import { signIn } from "next-auth/react"
import { Button } from "@/components/ui/button"

type MicrosoftIconProps = {
  className?: string
}

function MicrosoftIcon({ className }: MicrosoftIconProps) {
  return (
    <svg className={className} viewBox="0 0 24 24" aria-hidden="true" focusable="false">
      <path fill="var(--brand-microsoft-red)" d="M2 2h9v9H2z" />
      <path fill="var(--brand-microsoft-green)" d="M13 2h9v9h-9z" />
      <path fill="var(--brand-microsoft-blue)" d="M2 13h9v9H2z" />
      <path fill="var(--brand-microsoft-yellow)" d="M13 13h9v9h-9z" />
    </svg>
  )
}

export default function LoginButton({ staff, returnTo, preview = false, guestOnly = false, organisation = false }: { staff?: boolean; returnTo?: string; preview?: boolean; guestOnly?: boolean; organisation?: boolean }) {
  const { submit, problem } = useCustomerAction()
  const microsoft = () => {
    if (!preview) void signIn("azure-ad", { callbackUrl: completionAddress(staff ? "admin" : "customer", returnTo) })
  }
  if (organisation) {
    return <div className="login-choices">
      <Button size="lg" onClick={() => { if (!preview) void submit("signin/customer", returnTo) }}>Sign in with your organisation</Button>
      <Button variant="outline" onClick={microsoft}>Guest account</Button>
      {!guestOnly && <a className="ui-button ui-button-outline ui-button-size-default" href={preview ? undefined : staffLogin}>Partner staff</a>}
      {problem && <p role="alert">{problem}</p>}
    </div>
  }
  return (
    <Button className="login-button" variant="outline" size="lg" disabled={preview} onClick={microsoft}>
      <MicrosoftIcon className="auth-provider-icon" />
      <span>Sign in with Microsoft</span>
    </Button>
  )
}
