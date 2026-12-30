export function accountMethod(organisation: boolean, customerId: string | null) {
  if (organisation) return "Your organisation's account"
  if (customerId === null) return "Signed in as staff"
}
