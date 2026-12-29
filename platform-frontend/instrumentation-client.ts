import { endedMessage, signInEnded, watchesSignIn } from "./lib/session-ended"

// Install before hydration so direct reads and TanStack queries see the same response.
// Only intercept STYRIMP data requests. In particular Auth.js redirects are intentional.
const send = window.fetch
window.fetch = async (input, init) => {
  const url = new URL(input instanceof Request ? input.url : input, document.baseURI)
  if (url.origin !== location.origin || !watchesSignIn(url.pathname, init?.method ?? (input instanceof Request ? input.method : undefined)))
    return send(input, init)

  const response = await send(input, { ...init, redirect: "manual" })
  if (!signInEnded(response)) return response

  document.documentElement.dataset.signInEnded = "true"
  window.dispatchEvent(new Event("styrimp:sign-in-ended"))
  throw new Error(endedMessage)
}
