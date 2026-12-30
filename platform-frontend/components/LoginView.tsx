import Brand from "@/components/Brand"
import LoginButton from "@/components/LoginButton"
import ThemeToggle from "@/components/ThemeToggle"

export default function LoginView({ staff, disabled, notice, returnTo, errorMessage = null, preview = false, customerHost = false, organisation = false }: { staff?: boolean; disabled?: boolean; notice?: string; returnTo?: string; customerHost?: boolean; organisation?: boolean; errorMessage?: string | null; preview?: boolean }) {
  return (
    <main className="login-page">
      <section className="login-panel" aria-labelledby="login-title">
        <Brand />
        <h1 id="login-title" className="login-title">{staff ? "Partner staff sign-in" : "Your inbox isn't a service portal."}</h1>
        {errorMessage ? <div className="login-error" role="alert">{errorMessage}</div> : null}
        {notice && <p className="login-support" role="status">{notice}</p>}
        {!disabled && <LoginButton staff={staff} returnTo={returnTo} customerHost={customerHost} organisation={organisation} preview={preview} />}
        {staff ? <p className="login-support">Use your partner directory member account.<br />Customer? <a className="summary-link" href="/login">Sign in with your organisation</a></p>
          : organisation && <p className="login-support">Use your work or school account.<br />No access yet? Ask your partner administrator.</p>}
        <p className="login-version">Version {process.env.STYRIMP_VERSION} · <a className="legal-link" href="/legal">License and source</a></p>
      </section>
      <div className="login-art" aria-hidden="true"><div className="login-scene" /></div>
      <ThemeToggle className="login-theme" />
    </main>
  )
}
