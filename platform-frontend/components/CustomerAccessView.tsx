import Brand from "@/components/Brand"
import SignOutButton from "@/components/SignOutButton"
import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card"

const messages = {
  pending: ["Pending approval", "Your request is with your partner, who must approve it and give you a role. STYRIMP does not email you. Ask your partner to review it, then choose Check again."],
  person_suspended: ["Account suspended", "Your access to the customer portal has been suspended. Contact your partner."],
  organisation_suspended: ["Organisation suspended", "Your organisation’s access to the customer portal has been suspended. Contact your partner."],
  recovery_hold: ["Sign-in paused", "Sign-in is temporarily paused while your provider verifies access. No new request is needed."],
  refused: ["Access refused", "You cannot open the customer portal with this account. Your organisation may not be set up for sign-in yet, or your access was declined. Contact your partner."],
  mfa: ["Multifactor authentication needed", "Sign in again with multifactor authentication to open the customer portal."],
  account: ["Work or school account needed", "You used a personal Microsoft account. Sign in with the account of your organisation."],
  failed: ["Sign-in not finished", "STYRIMP could not check your access. Try again in a moment."],
  consent: ["Administrator approval needed", "Ask your organisation’s Microsoft administrator to approve this app. Then try signing in again."],
}

export default function CustomerAccessView({ state, account, preview = false }: {
  state: keyof typeof messages
  account?: { email?: string | null; name?: string | null; tid?: string }
  preview?: boolean
}) {
  const [title, message] = messages[state]
  return <main className="auth-shell">
    <Card className="auth-card customer-access">
      <CardHeader className="auth-card-header">
        <Brand />
        <h1 className="auth-card-title">{title}</h1>
        <CardDescription>{message}</CardDescription>
      </CardHeader>
      <CardContent className="auth-card-content">
        {state === "pending" && <div>
          <p>Tell your partner which account and organisation you used:</p>
          <strong>Account</strong><p>{account?.email || account?.name || "Name unavailable"}</p>
          <strong>Organisation (tenant ID)</strong><p>{account?.tid}</p>
        </div>}
        {(state !== "refused" || !account) && <a className="ui-button ui-button-default ui-button-size-default auth-secondary-button"
          href={preview ? "?state=on" : account ? "/dashboard" : "/login"}>{state === "pending" ? "Check again" : ["mfa", "refused", "account"].includes(state) ? "Sign in again" : "Try again"}</a>}
        {account && <SignOutButton organisation preview={preview} />}
      </CardContent>
    </Card>
  </main>
}
