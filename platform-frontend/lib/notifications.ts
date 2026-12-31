export const notificationPath = "/api/v1/admin/notifications"

export type NotificationForm = {
  enabled: boolean
  renewalReminders: boolean
  returnWindowReminders: boolean
  renewalLeadDays: number
  recipients: string[]
  host: string
  port: number
  security: "starttls" | "none"
  from: string
  username: string
}

export type CustomerDelivery = Pick<Delivery, "at" | "status">

export type NotificationSettings = NotificationForm & Branding & {
  logoPresent: boolean
  customerDeliveries: CustomerDelivery[]
  configured: boolean
  passwordPresent: boolean
  passwordChangedAt: string | null
  setupMessage: string | null
  jobsEnabled: boolean
  nextTestAt: string | null
  /** Names the saved mail settings. A save that returns it is refused when they have changed. */
  revision?: string
  lastDelivery: Delivery | null
  lastTest?: Delivery | null
  requestDeliveries?: Delivery[]
}

export type Delivery = {
  status: "waiting" | "sent" | "failed"
  reason: string | null
  at: string
  test: boolean
  sent: number
  total: number
}

export function mailBlocker(saved: NotificationSettings) {
  if (!saved.enabled && !saved.customerEnabled) return "Request emails are off. Turn on notifications and save settings."
  if (saved.enabled && !saved.recipients.length) return "No recipients. Add a recipient and save settings."
  if (!saved.configured) return saved.setupMessage || "Configure the mail server and save settings."
  if (!saved.jobsEnabled) return "Background jobs are off. Turn them on in Settings > General."
  return null
}

export function formValues({ enabled, recipients, host, port, security, from, username,
  renewalReminders = false, returnWindowReminders = false, renewalLeadDays = 30 }: NotificationForm): NotificationForm {
  return { enabled, recipients, host, port, security, from, username, renewalReminders, returnWindowReminders, renewalLeadDays }
}

export function validAddress(address: string) {
  const [user, domain, extra] = address.split("@")
  return address.length <= 254 && extra === undefined && user.length <= 64 &&
    /^[a-z0-9.!#$%&'*+/=?^_`{|}~-]+$/i.test(user) && !user.startsWith(".") && !user.endsWith(".") && !user.includes("..") &&
    Boolean(domain?.includes(".")) && domain.split(".").every(label => /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/i.test(label))
}

export function recipientError(address: string, recipients: string[]) {
  if (recipients.length >= 20) return "Remove a recipient before adding another. The limit is 20."
  if (!validAddress(address)) return "Enter one email address, such as orders@example.test."
  if (recipients.some(item => item.toLowerCase() === address.toLowerCase())) return "This recipient is already on the list."
  return ""
}

export function serverError(form: NotificationForm) {
  if (!Number.isInteger(form.renewalLeadDays) || form.renewalLeadDays < 8 || form.renewalLeadDays > 60)
    return "Enter a whole number from 8 to 60 for the first license reminder."
  if (form.port < 1 || form.port > 65535 || !Number.isInteger(form.port)) return "Enter a port from 1 to 65535."
  if (form.username && form.security !== "starttls") return "Select STARTTLS before using a username and password."
  if (!form.host && (form.from || form.username)) return "Enter a host name for the mail server."
  if (form.host && !validAddress(form.from)) return "Enter a valid sender email address."
  if (form.host && /[\s/@]/.test(form.host)) return "Enter the mail server host name without a protocol or port."
  return ""
}

/** Where a password goes. A password is typed for exactly these four values. */
export function mailServerChanged(before: NotificationForm, after: NotificationForm) {
  return before.host !== after.host || before.port !== after.port || before.security !== after.security || before.username !== after.username
}

export function needsNewPassword(saved: NotificationSettings, form: NotificationForm) {
  return saved.passwordPresent && (saved.host !== form.host.trim() || saved.port !== form.port ||
    saved.security !== form.security || saved.username !== form.username.trim())
}

export type Branding = {
  customerEnabled: boolean
  brandName: string
  brandColor: string
  brandFooter: string
  brandLogo?: string
  removeLogo?: boolean
}

export function brandValues({ customerEnabled, brandName, brandColor, brandFooter }: Branding): Branding {
  return { customerEnabled, brandName, brandColor, brandFooter }
}

export function brandError({ brandName, brandColor, brandFooter }: Branding) {
  if (brandColor && !/^#[a-f0-9]{6}$/i.test(brandColor)) return "Enter a six-digit hex colour starting with # or leave it empty."
  if (brandName.length > 60 || brandFooter.length > 300 ||
    [...brandName, ...brandFooter].some(c => c < " " || (c >= "\x7f" && c <= "\x9f") || c === "\u2028" || c === "\u2029"))
    return "Use a name of up to 60 characters and a footer of up to 300 without line breaks."
  return ""
}

export function logoSize(width: number, height: number) {
  const scale = Math.min(1, 1200 / width, 400 / height)
  return [Math.max(1, Math.round(width * scale)), Math.max(1, Math.round(height * scale))]
}

export async function encodeLogo(file: File) {
  if (!["image/png", "image/jpeg", "image/webp", "image/svg+xml"].includes(file.type))
    throw new Error("Choose a PNG, JPEG, WebP or SVG file.")
  const image = new Image()
  const url = URL.createObjectURL(file)
  try {
    image.src = url
    await image.decode()
    if (!image.naturalWidth || !image.naturalHeight) throw new Error()
    const canvas = document.createElement("canvas")
    const [width, height] = logoSize(image.naturalWidth, image.naturalHeight)
    const context = canvas.getContext("2d")
    if (!context) throw new Error()
    // Send only raster pixels. A detailed image may need another reduction to fit.
    for (let scale = 1; scale >= 0.125; scale /= 2) {
      canvas.width = Math.max(1, Math.round(width * scale))
      canvas.height = Math.max(1, Math.round(height * scale))
      context.drawImage(image, 0, 0, canvas.width, canvas.height)
      const png = canvas.toDataURL("image/png").split(",")[1]
      if (png && atob(png).length <= 256 * 1024) return png
    }
    throw new Error()
  } finally {
    URL.revokeObjectURL(url)
  }
}
