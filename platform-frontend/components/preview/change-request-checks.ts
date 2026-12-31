import type { ChangeCheck, ChangeKind } from "@/lib/change-requests"

/** The checklist of the API for each kind, as in docs/API.md, for the preview. */
export function checklistFor(kind: ChangeKind): ChangeCheck[] {
  const list: ChangeCheck[] = [{ code: "tenant", label: "I verified the customer tenant and all target addresses in Microsoft 365." }]
  if (kind.startsWith("create_")) list.push({ code: "available", label: "The domain is verified and accepted, and the address is unused and not reserved." })
  if (kind !== "create_user" && kind !== "create_shared_mailbox") {
    list.push({ code: "unprotected", label: "No target is privileged, an emergency or partner account, or the last administrator." })
    list.push({ code: "cloud", label: "No target is synchronised from an on-premises directory." })
  }
  if (kind.includes("mailbox")) {
    list.push({ code: "blocked", label: "The shared mailbox has sign-in blocked. I checked the 50 GB limit (100 GB with Exchange Online Plan 2) and licensing for archive and hold." })
    if (kind !== "create_shared_mailbox") list.push({ code: "delegate", label: kind === "add_mailbox_member"
      ? "I verified the delegate and mailbox license. Only Full Access changed." : "I verified the delegate. Only Full Access changed." })
  }
  if (kind.includes("group")) list.push({ code: "distribution", label: "I verified a static distribution group without security roles and an eligible recipient or owner." })
  if (kind === "create_user") list.push({ code: "handover", label: "I arranged separate initial password handover without assigning or buying a license." })
  if (kind === "assign_license") list.push({ code: "free_seat", label: "I verified usage location and an available seat before assignment. I did not buy a license." })
  if (kind === "remove_license") list.push({ code: "direct", label: "I verified a direct assignment and reviewed the impact of removal." })
  if (kind === "remove_group_owner") list.push({ code: "remaining_owner", label: "At least one other group owner remains." })
  if (kind === "create_distribution_group") list.push({ code: "initial_owner", label: "I verified the initial internal owner." })
  list.push({ code: "verified", label: "I made the requested change manually and verified the result." })
  return list
}
