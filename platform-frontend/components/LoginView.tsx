import Brand from "@/components/Brand"
import LoginButton from "@/components/LoginButton"
import ThemeToggle from "@/components/ThemeToggle"

export default function LoginView({ errorMessage = null, preview = false, guestOnly = false, organisation = false }: { guestOnly?: boolean; organisation?: boolean; errorMessage?: string | null; preview?: boolean }) {
  return (
    <main className="login-page">
      <section className="login-panel" aria-labelledby="login-title">
        <Brand />
        <h1 id="login-title" className="login-title">{"Your inbox isn't a service portal."}</h1>
        {errorMessage ? <div className="login-error" role="alert">{errorMessage}</div> : null}
        <LoginButton guestOnly={guestOnly} organisation={organisation} preview={preview} />
        <p className="login-support">Use your work or school account.<br />No access yet? Ask your partner administrator.</p>
        <p className="login-version">Version {process.env.STYRIMP_VERSION} · <a className="legal-link" href="/legal">License and source</a></p>
      </section>
      <div className="login-art" aria-hidden="true"><div className="login-scene" /></div>
      <ThemeToggle className="login-theme" />
    </main>
  )
}
