import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card"
import Link from "next/link"
import Brand from "@/components/Brand"
import { sourceLink } from "@/lib/source"

export default function RoleRequiredView({ preview = false }: { preview?: boolean }) {
  const guide = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/APP-MSP.md#usual-errors"
  return (
    <main className="auth-shell">
      <Card className="auth-card">
        <CardHeader className="auth-card-header">
          <Brand />
          <h1 className="auth-card-title">No role assigned</h1>
          <CardDescription>Your account signed in but has no STYRIMP role, so you were signed out. Ask your partner administrator for access.</CardDescription>
        </CardHeader>
        <CardContent className="auth-card-content">
          <p><strong>Setting up STYRIMP yourself?</strong> In Microsoft Entra, open Enterprise apps, then STYRIMP - MSP, then Users and groups. Add your account with the role Partner Admin. Then sign in again: a new role only appears after a new sign-in. <a className="summary-link" href={guide} target="_blank" rel="noreferrer">Read the steps and the usual errors</a></p>
          <Link href={preview ? "/preview/login" : "/login"} className="ui-button ui-button-outline ui-button-size-default auth-secondary-button">
            Back to sign in
          </Link>
        </CardContent>
      </Card>
    </main>
  )
}
