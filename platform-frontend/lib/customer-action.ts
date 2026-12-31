import { useState } from "react"
import { registrationDrafts } from "./registration-drafts"

// Use the customer instance without changing next-auth/react's global base path.
export function useCustomerAction() {
  const [problem, setProblem] = useState("")
  async function submit(action: "signin/customer" | "signout", target?: string) {
    setProblem("")
    try {
      const response = await fetch("/api/customer-auth/csrf", { cache: "no-store" })
      const { csrfToken } = await response.json()
      if (!response.ok || !csrfToken) throw new Error()
      const form = document.createElement("form")
      form.method = "post"
      form.action = "/api/customer-auth/" + action
      for (const [name, value] of Object.entries({ csrfToken, callbackUrl: action === "signout" ? "/login" : target ?? "/dashboard" })) {
        const field = document.createElement("input")
        field.type = "hidden"
        field.name = name
        field.value = value
        form.append(field)
      }
      // Only now is the sign-out certain to be sent.
      if (action === "signout") registrationDrafts.clear()
      document.body.append(form)
      form.submit()
    } catch {
      setProblem(action === "signout" ? "You are still signed in. Try signing out again." : "Sign-in could not start. Try again.")
    }
  }
  return { submit, problem }
}
