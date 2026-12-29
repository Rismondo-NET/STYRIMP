export const endedMessage = "Your sign-in has ended. Reload the page to continue. Copy anything you have typed first."

// Settings > General reads its status while the host changes the addresses. The session can end and come back there.
export function watchesSignIn(path: string, method = "GET") {
  return /^\/api\/(?:me$|admin\/|v1\/)/.test(path) && !(path === "/api/v1/admin/general" && method === "GET")
}

export function signInEnded(response: Response) {
  if (response.status === 401 || response.redirected || response.type === "opaqueredirect" ||
      (response.status >= 300 && response.status < 400 && response.status !== 304)) return true
  if (response.status === 204 || response.status === 205 || response.headers.get("content-length") === "0" || !response.body) return false
  const type = response.headers.get("content-type")?.split(";")[0].trim().toLowerCase()
  if (type === "text/html") return true
  // Preserve ordinary API errors, the two download formats and answers without content, which arrive without a type.
  return response.ok && Boolean(type) && type !== "application/pdf" && type !== "text/csv" &&
    type !== "application/json" && !type?.endsWith("+json")
}
