const root = "/api/v1/platform-certificate"
const integration = "/api/v1/integration"
const uuid = "[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}"
const deployment = new RegExp(`^${root}/deployments/${uuid}$`, "i")
const customerData = new RegExp(`^${integration}/customers/${uuid}/(devices|subscriptions|requests|billing-estimate|activity)$`)
const cursor = new RegExp(`^${uuid}$`)
const bearer = new RegExp(`^Bearer (?:stycert|styapi)_${uuid}\\.[A-Za-z0-9_-]{43}$`)
const failures = new Map<string, number>()
let minute = 0
let total = 0

function refusal(status: number, error: string) {
  const headers = new Headers({ "Cache-Control": "no-store" })
  if (status === 429) headers.set("Retry-After", "60")
  return Response.json({ error }, { status, headers })
}

export async function proxyCertificate(request: Request, api: string, send = fetch) {
  const { pathname, search } = new URL(request.url)
  const post = request.method === "POST" && pathname === root + "/deployments"
  if (search || !(post || (request.method === "GET" && (pathname === root || deployment.test(pathname)))))
    return refusal(404, "Choose a certificate resource.")

  return forward(request, api + pathname, send)
}

export async function proxyIntegration(request: Request, api: string, send = fetch) {
  const { pathname, searchParams } = new URL(request.url)
  const list = pathname === integration + "/customers" || customerData.test(pathname)
  if (request.method !== "GET" || (!list && pathname !== integration && pathname !== integration + "/platform"))
    return refusal(404, "Choose an integration resource.")

  const query = new URLSearchParams()
  for (const [key, value] of searchParams) {
    if (!list || query.has(key) || !(key === "limit" && /^[1-9]\d{0,2}$/.test(value) && Number(value) <= 200 ||
      key === "cursor" && cursor.test(value)))
      return refusal(400, "Use a limit from 1 to 200 and the cursor from the previous page.")
    query.set(key, value)
  }
  return forward(request, api + pathname + (query.size ? "?" + query : ""), send)
}

// Caddy replaces X-Console-Peer with the socket peer. It never crosses the
// second hop. Only the bearer and a validated deployment body can pass through.
async function forward(request: Request, url: string, send: typeof fetch) {
  const current = Math.floor(Date.now() / 60_000)
  if (minute !== current) {
    failures.clear()
    minute = current
    total = 0
  }
  const peer = request.headers.get("x-console-peer") || "local"
  if ((failures.get(peer) || 0) >= 15 || total >= 300)
    return refusal(429, "Too many failed sign-ins. Wait one minute and try again.")
  function failed() {
    if (total >= 300) return
    total++
    failures.set(peer, (failures.get(peer) || 0) + 1)
  }

  const authorization = request.headers.get("authorization") || ""
  if (!bearer.test(authorization)) {
    failed()
    return refusal(401, "Supply a valid API credential.")
  }
  const headers = new Headers({ authorization })
  let body: Buffer<ArrayBuffer> | undefined
  if (request.method === "POST") {
    if (!/^application\/json(?:;|$)/i.test(request.headers.get("content-type") || ""))
      return refusal(415, "Send the deployment as JSON.")
    headers.set("content-type", "application/json")
    const reader = request.body?.getReader()
    if (!reader) return refusal(400, "Send the deployment as JSON.")
    const chunks: Uint8Array[] = []
    let size = 0
    for (;;) {
      const { done, value } = await reader.read()
      if (done) break
      size += value.byteLength
      if (size > 1_450_000) {
        await reader.cancel()
        return refusal(413, "Send a PFX of at most 1 MiB.")
      }
      chunks.push(value)
    }
    body = Buffer.concat(chunks)
  }

  try {
    const response = await send(url, {
      method: request.method, headers, body, redirect: "error", cache: "no-store", credentials: "omit",
    })
    if (response.status === 401) failed()
    const result = new Headers({ "content-type": "application/json", "cache-control": "no-store" })
    const retry = response.headers.get("retry-after")
    if (retry) result.set("retry-after", retry)
    if (!response.headers.get("content-type")?.startsWith("application/json"))
      return refusal(502, "The API did not return a result. Try reading it again.")
    return new Response(response.body, { status: response.status, headers: result })
  } catch {
    return refusal(502, "The API is unavailable. Try reading the result again.")
  }
}
