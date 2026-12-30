// Inputs come from the server session and the API's authenticated /me response.
export function accountMethod(organisation: boolean, customerId: string | null, home: string, partner?: string) {
  const tenant = (value?: string) => value && /^[a-f\d]{8}(?:-[a-f\d]{4}){3}-[a-f\d]{12}$/i.test(value)
    && value !== "00000000-0000-0000-0000-000000000000" ? value.toLowerCase() : undefined
  if (organisation) return "Your organisation's account"
  if (customerId === null) return "Signed in as staff"
  if (!customerId || !tenant(home) || !tenant(partner)) return undefined
  return tenant(home) === tenant(partner) ? undefined : "Guest of your provider"
}
