import type { ManualSteps } from "./change-requests.ts"

// Only the partner pages supply these guides. The destination never depends on a request.
const microsoft = { label: "Microsoft 365 admin center", href: "https://admin.microsoft.com/" }
const exchange = { label: "Exchange admin center", href: "https://admin.exchange.microsoft.com/" }
const entra = { label: "Microsoft Entra admin center", href: "https://entra.microsoft.com/" }

const license = {
  centre: microsoft,
  path: "Users > Active users. Select the person, then Licenses and Apps > Licenses.",
  fields: { subjectAddress: "Person", productTitle: "License", productId: "Product ID for reference" },
}
const account = {
  centre: entra,
  path: "Entra ID > Users > All users. Select the person, then Account status > Edit.",
  fields: { subjectAddress: "Person" },
}
const delegation = {
  centre: exchange,
  path: "Recipients > Mailboxes. Select the shared mailbox, then Manage mailbox delegation. Edit Read and manage (Full Access).",
  fields: { containerAddress: "Shared mailbox", subjectAddress: "Delegate" },
}
const mailboxChecks = "Confirm mailbox sign-in is blocked and the delegate has a licensed internal Exchange Online mailbox."
const permissions = "Full Access alone does not allow sending mail. Leave Send As and Send on Behalf unchanged."
const propagation = "Allow up to 60 minutes for permissions to take effect."
const lists = "Recipients > Groups > Distribution list"
const group = {
  centre: exchange,
  path: lists + ". Select the group, then Members.",
}
const member = {
  ...group,
  path: group.path + " For lists over 5,000 members, verify search results in the Microsoft 365 admin center.",
  fields: { containerAddress: "Distribution list", subjectAddress: "Member" },
}
const owner = { ...group, fields: { containerAddress: "Distribution list", subjectAddress: "Owner" } }
const address = "Confirm the domain is verified and accepted. Check the address is free and unreserved."

export const manualSteps: ManualSteps = {
  assign_license: {
    ...license,
    before: "Verify the person’s usage location. Check Billing > Licenses. Stop if already assigned or no seat is free.",
    change: "Select only the requested license. Keep other selections and choose Save changes.",
    verify: "Reopen the user. Check the license is selected and the product has no assignment error for this person.",
    undo: "Clear just this direct assignment and save after checking the impact on data.",
  },
  remove_license: {
    ...license,
    before: "Under Billing > Licenses, open the product. Confirm the person is listed directly. Check mailbox and file retention first.",
    change: "Clear only the requested license and choose Save changes. Leave group assignments alone.",
    verify: "Check the direct assignment is gone and other licenses are unchanged.",
    undo: "If a seat is free, reselect the product and save. Check data availability separately.",
  },
  create_user: {
    centre: entra,
    path: "Entra ID > Users > New user > Create new user.",
    fields: { subjectName: "Display name", subjectAddress: "User principal name" },
    before: address + " Arrange a secure handover with the person.",
    change: "Enter the display name and the part before @ as the username. Select the matching domain. Auto-generate the password and copy it before you choose Create. Skip assignments. Choose Review + create, then Create.",
    verify: "Check the sign-in address and that no license was assigned. Give the initial password securely to the verified person outside STYRIMP.",
    undo: "Block sign-in. Only with approval and after checking for data, select the new account in Users and choose Delete user.",
  },
  disable_user: {
    ...account,
    before: "Confirm the person and check that another administrator retains access.",
    change: "Clear Account enabled and select Save. Blocking can take up to 24 hours. Open sessions may continue. Escalate urgent sign-out separately.",
    verify: "Reopen the account and confirm Account enabled is clear.",
    undo: "Select Account enabled and save.",
  },
  enable_user: {
    ...account,
    before: "Confirm why sign-in was blocked and that it is safe to restore access.",
    change: "Select Account enabled and choose Save.",
    verify: "Reopen the account and check Account enabled is selected.",
    undo: "Clear Account enabled and save. Open sessions may continue.",
  },
  create_shared_mailbox: {
    centre: microsoft,
    path: "Teams & Groups > Shared mailboxes > Add a shared mailbox.",
    fields: { subjectName: "Mailbox name", subjectAddress: "Mailbox address" },
    before: address + " Check storage (50 GB unlicensed, 100 GB with Exchange Online Plan 2), archive and hold licensing.",
    change: "Enter the name. Correct the suggested address to match the request and select Save changes. Skip adding members.",
    verify: "Reopen the mailbox and check the address. Confirm sign-in is blocked under Users > Active users.",
    undo: "Check for mail, retention and holds. Remove only the new, unused mailbox with separate approval.",
  },
  add_mailbox_member: {
    ...delegation,
    before: mailboxChecks + " Check the delegate lacks access and the mailbox has fewer than 25 users.",
    change: "Choose Add permissions, select the delegate and save. " + permissions,
    verify: "Reopen Full Access and confirm the delegate appears. " + propagation,
    undo: "Select this delegate under Full Access, remove the new permission and save.",
  },
  remove_mailbox_member: {
    ...delegation,
    before: "Confirm a direct grant. Do not edit group access.",
    change: "Select the delegate, remove only Full Access and save. " + permissions,
    verify: "Reopen Full Access. Check the direct grant is gone and look for access through groups. " + propagation,
    undo: "Under Full Access, choose Add permissions, select the delegate and save.",
  },
  create_distribution_group: {
    centre: exchange,
    path: lists + " > Add a group > Distribution > Next.",
    fields: { containerName: "Group name", containerAddress: "Group address", subjectAddress: "First owner" },
    before: address + " Verify the first owner is internal and eligible.",
    change: "Enter the name, select the first owner and set the group address. Review the details, then choose Create group.",
    verify: "Reopen the static list. Check the address and confirm the owner under Members.",
    undo: "Confirm the list is unused. With separate approval, select the new list and choose Delete group.",
  },
  add_group_member: {
    ...member,
    before: "Verify a static distribution list and an eligible recipient who is absent from the member list.",
    change: "Add the person as a member and save. Leave owners unchanged.",
    verify: "Reopen Members and confirm the address appears among members.",
    undo: "Remove this member and save.",
  },
  remove_group_member: {
    ...member,
    before: "Verify a static distribution list and confirm the address is a direct member.",
    change: "Remove the person from the member list and save. Leave owners unchanged.",
    verify: "Reopen Members and confirm the address is absent from the member list.",
    undo: "Add this member back and save.",
  },
  add_group_owner: {
    ...owner,
    before: "Verify a static distribution list and an eligible owner who is absent from the owner list.",
    change: "Add the person as an owner and save. Leave membership unchanged.",
    verify: "Reopen Members and check the new and previous owners are listed.",
    undo: "Remove the new owner and save only if another owner remains.",
  },
  remove_group_owner: {
    ...owner,
    before: "Verify a static distribution list and the current owners. Stop if this is the last owner.",
    change: "Remove the person from the owner list and save. Leave membership unchanged.",
    verify: "Reopen Members. Confirm the person is no longer an owner and at least one other owner remains.",
    undo: "Add this owner back and save.",
  },
}
