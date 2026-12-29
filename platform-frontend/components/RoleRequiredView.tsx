import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card"
import Link from "next/link"
import Brand from "@/components/Brand"

export default function RoleRequiredView({ preview = false }: { preview?: boolean }) {
  return (
    <main className="auth-shell">
      <Card className="auth-card">
        <CardHeader className="auth-card-header">
          <Brand />
          <h1 className="auth-card-title">No role assigned</h1>
          <CardDescription>Your account signed in but has no STYRIMP role, so you were signed out. Ask your partner administrator for access.</CardDescription>
        </CardHeader>
        <CardContent className="auth-card-content">
          <Link href={preview ? "/preview/login" : "/login"} className="ui-button ui-button-outline ui-button-size-default auth-secondary-button">
            Back to sign in
          </Link>
        </CardContent>
      </Card>
    </main>
  )
}
