import assert from "node:assert/strict"

export async function checkManifestPrivacy(newTab) {
  const events = []
  const { visit, wait, send, evaluate } = await newTab(method => {
    if (/^(Network.requestWillBeSent|Runtime.consoleAPICalled|Runtime.exceptionThrown|DOMStorage\.domStorageItems?)/.test(method))
      events.push(method)
  })
  await visit("client-secrets?state=configured")
  for (const domain of ["Network", "Runtime", "DOMStorage"]) await send(domain + ".enable")
  const snapshot = () => evaluate("JSON.stringify([location.href, document.cookie, localStorage, sessionStorage])")
  const before = await snapshot()
  const open = 'document.querySelector("button[aria-label^=\'Check manifest for\']").click()'
  await evaluate(open)
  await wait('document.activeElement.matches("textarea")')
  events.length = 0
  for (const file of [false, true]) {
    await evaluate(`(() => {
      const transfer = new DataTransfer()
      const json = JSON.stringify({ appId: "00000000-0000-0000-0000-000000000002",
        displayName: "<img src=/manifest-test>", passwordCredentials: [{ secretText: "private-marker" }] })
      if (${file}) {
        const input = document.querySelector('.modal-content input[type=file]')
        transfer.items.add(new File([json], "app.json"))
        input.files = transfer.files
        input.dispatchEvent(new Event("change", { bubbles: true }))
      } else {
        transfer.setData("text/plain", json)
        document.activeElement.dispatchEvent(new ClipboardEvent("paste", { clipboardData: transfer, bubbles: true, cancelable: true }))
      }
    })()`)
    await wait('document.querySelector(".modal-content").innerText.includes("Possible secret detected")')
    assert.ok(await evaluate('!document.body.innerHTML.includes("private-marker") && !document.querySelector(".modal-content img") && !document.querySelector("textarea").value'))
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape" })
    await wait('!document.querySelector(".modal-content")')
    await evaluate(open)
    await wait('document.activeElement.matches("textarea")')
    assert.ok(await evaluate('!document.querySelector(".modal-content").innerText.includes("Possible secret detected")'))
  }
  assert.equal(await snapshot(), before)
  assert.deepEqual(events, [], "Manifest input must stay local and silent")
}
