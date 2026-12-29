import Link from "next/link"
import Brand from "@/components/Brand"
import SignOutButton from "@/components/SignOutButton"
import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card"

export default function SignInProblemView({ title, message, login = "/login", retry }: { title: string; message: string; login?: string; retry?: string }) {
  return (
    <main className="auth-shell">
      <Card className="auth-card">
        <CardHeader className="auth-card-header">
          <Brand />
          <h1 className="auth-card-title">{title}</h1>
          <CardDescription>{message}</CardDescription>
        </CardHeader>
        <CardContent className="auth-card-content">
          {retry
            ? <><a href={retry} className="ui-button ui-button-default ui-button-size-default auth-secondary-button">Try again</a><SignOutButton /></>
            : <Link href={login} className="ui-button ui-button-outline ui-button-size-default auth-secondary-button">Back to sign in</Link>}
        </CardContent>
      </Card>
    </main>
  )
}
