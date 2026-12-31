import type { Branding } from "../../lib/notifications"

// Fixture-only preview. Build a detached document so user text never becomes markup.
export function previewMessage(brand: Branding, savedLogo?: string, license = false) {
  const name = brand.brandName.trim() || "STYRIMP"
  const logo = brand.brandLogo || (!brand.removeLogo && savedLogo)
  const doc = document.implementation.createHTMLDocument()
  const palette = getComputedStyle(document.documentElement)
  const token = (key: string) => palette.getPropertyValue("--" + key)
  const background = brand.brandColor || token("console-sidebar-start")
  const style = doc.createElement("style")
  style.textContent = `
    :root { color-scheme: light; }
    body { font: 14px/1.5 "Segoe UI", Arial, sans-serif; margin: 0; padding: 24px 12px; background: ${token("background")}; color: ${token("foreground")}; }
    article { max-width: 600px; margin: auto; overflow: hidden; border-radius: 6px; background: ${token("card")}; border: 1px solid ${token("border")}; }
    header { background: ${background}; padding: 16px 28px; color: ${token("brand-white")}; color: contrast-color(${background}); overflow-wrap: anywhere; font-size: 20px; font-weight: 600; }
    img { display: block; max-width: 180px; max-height: 40px; }
    main { padding: 28px; }
    small, footer { color: ${token("muted-foreground")}; }
    h1 { font-size: 22px; margin: 4px 0 8px; }
    b { display: inline-block; margin-top: 24px; padding: 11px 20px; border-radius: 6px; background: ${token("primary")}; color: ${token("primary-foreground")}; }
    footer { padding: 14px 28px; border-top: 1px solid ${token("border")}; background: ${token("table-header-background")}; font-size: 12px; overflow-wrap: anywhere; }`
  doc.head.append(style)
  doc.body.innerHTML = `<article><header></header><main><small>Notification test</small>
    <h1>Email notifications work</h1>This is a test of email notifications for customer license and Azure requests. No request was created.
    <div><b>Open notification settings</b></div></main><footer></footer></article>`
  if (license) doc.querySelector("main")!.innerHTML = `<small>License reminders</small>
    <h1>2 license deadlines</h1>Check the subscriptions in Partner Center before making changes. Times are shown for Vienna.
    <p>Customer · Example customer</p><p>Business · Return window closes 09.05.2027 12:00 (UTC+02:00).</p>
    <p>Office · Last day of term 15.05.2027. Renews with 12 seats.</p><div><b>Open licenses</b></div>`
  const header = doc.querySelector("header")!
  if (logo) {
    const image = doc.createElement("img")
    image.alt = name
    image.src = "data:image/png;base64," + logo
    header.append(image)
  } else header.textContent = name
  if (license) {
    doc.querySelector("footer")!.textContent = `Sent by ${name} because this address is on the list in Settings > Notifications. ${brand.brandFooter}`
    return { subject: "2 license deadlines" + (brand.brandName ? " — " + name : ""), html: doc.documentElement.outerHTML }
  }
  doc.querySelector("footer")!.textContent = `Sent by ${name} because a partner administrator sent a test email. ${brand.brandFooter}`
  return { subject: name + " notification test", html: doc.documentElement.outerHTML }
}
