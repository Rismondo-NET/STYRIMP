export const endedMessage = "Your sign-in has ended. Reload the page to continue. Copy anything you have typed first."

export function signInEnded(response: Response) {
  if (response.status === 401 || response.redirected || response.type === "opaqueredirect" ||
      (response.status >= 300 && response.status < 400 && response.status !== 304)) return true
  if (response.status === 204 || response.status === 205 || response.headers.get("content-length") === "0" || !response.body) return false
  const type = response.headers.get("content-type")?.split(";")[0].trim().toLowerCase()
  if (type === "text/html") return true
  // Preserve ordinary API errors, empty responses and the two download formats.
  return response.ok && type !== "application/pdf" && type !== "text/csv" &&
    type !== "application/json" && !type?.endsWith("+json")
}
