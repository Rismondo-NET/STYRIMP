import Link from "next/link"
import Brand from "@/components/Brand"
import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card"
import { sourceLink } from "@/lib/source"

export const metadata = { title: "License and source · STYRIMP" }

export default function LegalPage() {
  const version = process.env.STYRIMP_VERSION!
  return <main className="auth-shell">
    <Card className="auth-card">
      <CardHeader className="auth-card-header">
        <Brand />
        <h1 className="auth-card-title">License and source</h1>
        <CardDescription>STYRIMP version {version} is licensed under AGPL-3.0-only.</CardDescription>
      </CardHeader>
      <CardContent className="auth-card-content">
        <a className="legal-link" href={sourceLink(version)} rel="noreferrer">Source code for v{version}</a>
        <a className="legal-link" href="/legal/license">License text</a>
        <a className="legal-link" href="/legal/notices">Third-party notices</a>
        <a className="legal-link" href="/third-party-licenses.txt">Third-party licenses</a>
        <Link href="/" prefetch={false} className="ui-button ui-button-outline ui-button-size-default">Return to STYRIMP</Link>
      </CardContent>
    </Card>
  </main>
}
