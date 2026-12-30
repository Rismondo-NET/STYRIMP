import Link from "next/link"
import Brand from "@/components/Brand"
import RetryLink from "@/components/RetryLink"
import SignOutButton from "@/components/SignOutButton"
import { Card, CardContent, CardDescription, CardHeader } from "@/components/ui/card"

export default function SignInProblemView({ title, message, login = "/login", retry, wait }: { title: string; message: string; login?: string; retry?: string; wait?: { seconds: number; until: number } }) {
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
            ? <><RetryLink href={retry} wait={wait} /><SignOutButton /></>
            : <Link href={login} className="ui-button ui-button-outline ui-button-size-default auth-secondary-button">Back to sign in</Link>}
        </CardContent>
      </Card>
    </main>
  )
}
