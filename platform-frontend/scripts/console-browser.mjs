import { spawn } from "node:child_process"
import { once } from "node:events"
import { mkdtempSync, rmSync } from "node:fs"
import { createServer } from "node:net"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { setTimeout as delay } from "node:timers/promises"

async function previewOrigin() {
  if (process.env.CONSOLE_PREVIEW_PORT) return "http://127.0.0.1:" + Number(process.env.CONSOLE_PREVIEW_PORT)
  for (let port = 3500; port <= 3520; port++) {
    const probe = createServer()
    try {
      probe.listen(port, "127.0.0.1")
      await once(probe, "listening")
      probe.close()
      return "http://127.0.0.1:" + port
    } catch (error) {
      if (error.code !== "EADDRINUSE") throw error
    }
  }
  throw new Error("No free preview port")
}

async function connect(url, onEvent) {
  const socket = new WebSocket(url)
  await once(socket, "open")
  let id = 0
  const requests = new Map()
  socket.onclose = () => {
    for (const { reject } of requests.values()) reject(new Error("Chrome disconnected"))
    requests.clear()
  }
  socket.onmessage = ({ data }) => {
    const message = JSON.parse(data)
    if (message.method) onEvent?.(message.method)
    if (!requests.has(message.id)) return
    const { resolve, reject } = requests.get(message.id)
    requests.delete(message.id)
    if (message.error) reject(new Error(message.error.message))
    else resolve(message.result)
  }
  return (method, params = {}) => new Promise((resolve, reject) => {
    requests.set(++id, { resolve, reject })
    socket.send(JSON.stringify({ id, method, params }))
  })
}

async function newTab(browser, http, origin, onEvent) {
  const { targetId } = await browser("Target.createTarget", { url: "about:blank" })
  const tabs = await (await fetch(http + "/json/list")).json()
  const send = await connect(tabs.find(tab => tab.id === targetId).webSocketDebuggerUrl, onEvent)
  async function evaluate(expression) {
    const { result, exceptionDetails } = await send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true })
    if (exceptionDetails) throw new Error(exceptionDetails.exception?.description ?? exceptionDetails.text)
    return result.value
  }
  async function wait(condition) {
    for (let i = 0; i < 200; i++) {
      if (await evaluate('Boolean(' + condition + ')')) return
      await delay(50)
    }
    throw new Error('Timed out waiting for ' + condition + '\n' + await evaluate('document.body.innerText.slice(0,500)'))
  }
  async function visit(page) {
    await evaluate("window.previousPage = true")
    await send("Page.navigate", { url: origin + "/preview/" + page })
    await wait('!window.previousPage && document.readyState === "complete" && document.querySelector(".portal-nav")')
    await evaluate("document.fonts.ready.then(() => true)")
    // A working React handler shows that the shell is hydrated.
    await wait('document.querySelector(".command-dialog").open || (document.querySelector(".command-trigger").click(), false)')
    // The close event returns focus. It arrives after the dialog has closed.
    await evaluate(`new Promise(done => {
      const dialog = document.querySelector(".command-dialog")
      dialog.addEventListener("close", () => done(true), { once: true })
      dialog.close()
    })`)
  }
  const resize = (width, height = 900) => send("Emulation.setDeviceMetricsOverride", { width, height, mobile: false, deviceScaleFactor: 1 })
  const scheme = value => send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-color-scheme", value }] })
  return { send, evaluate, wait, visit, resize, scheme }
}

async function stop(child) {
  if (child.pid && child.exitCode === null && !child.signalCode) {
    const exited = once(child, "exit")
    child.kill()
    await exited
  }
}

export async function withPreview(run) {
  const origin = process.env.PORT ? "http://127.0.0.1:" + Number(process.env.PORT) : await previewOrigin()
  const server = spawn(process.execPath, ["scripts/demo.mjs"], { env: { ...process.env, PORT: new URL(origin).port }, stdio: ["ignore", "pipe", "inherit"] })
  try {
    server.stdout.resume()
    for (let i = 0; i < 200; i++) {
      if (server.exitCode !== null || i === 199) throw new Error("Preview server failed to start")
      const response = await fetch(origin + "/preview/admin-overview", { redirect: "error" }).catch(() => null)
      if (response) {
        await response.body.cancel()
        if (!response.ok) throw new Error("Preview returned HTTP " + response.status)
        break
      }
      await delay(50)
    }
    await withChrome(origin, run)
  } finally {
    await stop(server)
  }
}

export async function withChrome(origin, run) {
  const profile = mkdtempSync(join(tmpdir(), "console-"))
  const chrome = spawn("google-chrome", ["--headless", "--no-first-run", "--disable-background-networking", "--disable-component-update",
    "--disable-sync", "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", "--remote-debugging-port=0", "--user-data-dir=" + profile, "about:blank"])
  try {
    const url = await new Promise((resolve, reject) => {
      chrome.on("error", reject)
      let log = ""
      chrome.stderr.on("data", data => {
        log += data
        const match = log.match(/DevTools listening on (ws:\/\/\S+)\n/)
        if (match) resolve(match[1])
      })
      chrome.on("exit", () => reject(new Error(log)))
    })
    const browser = await connect(url)
    const http = "http://" + new URL(url).host
    await run(onEvent => newTab(browser, http, origin, onEvent))
  } finally {
    await stop(chrome)
    rmSync(profile, { recursive: true, force: true, maxRetries: 3 })
  }
}
