# Restrict guest access to STYRIMP

Use this guide in the **partner directory**. The aim is to let customer guests
use STYRIMP with multifactor authentication (MFA), block other resources in
that directory and block legacy sign-in even to STYRIMP.

**STYRIMP does not check or change these directory settings.** **Settings > Customer sign-in** lists guests
and shows which are suspended. On every request STYRIMP checks the guest’s individual suspension,
customer status, role and modules. It cannot tell what else they can open in your directory. This guide follows
Microsoft documentation. No live tenant was used. While **Settings > Customer sign-in > New guests**
is on, a first sign-in can already activate customer access. Turn it on only
while you add guests. Use a test customer with no real data.

## Before you start

Without Entra ID P1 or a plan that includes it, you can enable security defaults for MFA and
protection against legacy sign-in. Security defaults cannot restrict guests to STYRIMP.

- Check your [Conditional Access licence](https://learn.microsoft.com/en-us/entra/identity/conditional-access/overview) (Entra ID P1 or a plan that includes it)
  and [external user billing](https://learn.microsoft.com/en-us/entra/external-id/external-identities-pricing). Check [active and eligible directory roles](https://learn.microsoft.com/en-us/entra/identity/role-based-access-control/view-assignments).
  The P2 view shows eligibility. If you cannot inspect it, record a gap.
- Test two [cloud-only emergency administrator accounts](https://learn.microsoft.com/en-us/entra/identity/role-based-access-control/security-emergency-access).
  Keep them out of the guest group. Record the current settings and assignments.
- Have a [Conditional Access Administrator](https://learn.microsoft.com/en-us/entra/identity/conditional-access/plan-conditional-access) create the policies,
  a [Security Administrator](https://learn.microsoft.com/en-us/entra/external-id/cross-tenant-access-settings-b2b-collaboration) review trust, a [User Administrator](https://learn.microsoft.com/en-us/entra/external-id/add-users-administrator)
  manage guests and a [Cloud Application Administrator](https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/assign-user-or-group-access-portal) assign the app.
  Arrange [sign-in log access](https://learn.microsoft.com/en-us/entra/identity/monitoring-health/howto-access-activity-logs) for the reviewer.
- Create an empty [assigned security group](https://learn.microsoft.com/en-us/entra/fundamentals/how-to-manage-groups) for portal guests.
  Use direct members. Start with one test guest using a customer Entra work account.
  Check existing policies for conflicts before adding anyone.

## Check the whole directory

1. Follow the **Baseline scopes settings** link in [Microsoft's rollout guide](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-enforcement-resource-exclusions).
   The progressive rollout began **15 June 2026**. Check your tenant.
   **Enable enforcement** covers requests for basic directory scopes even when
   an All resources policy excludes an app. **Disable enforcement** retains
   the old gap temporarily. **Customize behavior** keeps it for selected policies.
   The switch applies to the **whole tenant** and takes effect at once.
   Review the impact on other apps before changing this. Proceed only with
   **Enable enforcement**. Record who checked it and when. Check again after policy or settings changes.
2. Check **Conditional Access > Settings (Preview) > Global exclusions**.
   [Account onboarding and recovery (Preview)](https://learn.microsoft.com/en-us/entra/identity/conditional-access/policy-require-identity-verification) can exempt those requests
   from **all** policies targeting All resources across the tenant. User action
   policies still apply. Without the exemption, a block can interrupt setup.
   Do not turn it on to fix one guest. If it is already on, it also weakens
   the guest block. Record that as a gap and decide with its owner whether it
   can be turned off before you continue. The preview identity verification
   journeys do not support B2B guests.
3. As User Administrator, open **External Identities > External collaboration settings**.
   Select **Guest user access is restricted to properties and memberships of
   their own directory objects** and save. This [directory visibility setting](https://learn.microsoft.com/en-us/entra/identity/users/users-restrict-guest-permissions)
   affects **every guest**, requires no extra licence and can disrupt Forms,
   Project Online, Viva Engage and Planner in SharePoint. Test those services
   first. A change can take up to 15 minutes. Review Teams access and administrator roles separately.

## Create three policies

In [Entra ID > Conditional Access > Policies](https://learn.microsoft.com/en-us/entra/identity/conditional-access/plan-conditional-access), choose **New policy**
for each table. Leave other conditions, exclusions and session controls empty.
Use the [sign-in registration](INSTALL.md#two-separate-app-registrations), never
the Partner Center integration. Check the [target resources](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-cloud-apps),
[client types](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-conditions) and [grant controls](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-grant).

Alternatively, adapt these [Microsoft Graph policy bodies](https://learn.microsoft.com/en-us/graph/api/conditionalaccessroot-post-policies).
Replace the group placeholder with its object ID and the [application placeholder](https://learn.microsoft.com/en-us/graph/api/resources/conditionalaccessapplications)
with the client ID of STYRIMP - MSP. Keep the [state](https://learn.microsoft.com/en-us/graph/api/resources/conditionalaccesspolicy) as shown.
Use one creation method only.

### STYRIMP guests - block other resources

| Setting | Value |
| --- | --- |
| Users | Include the portal guest group only |
| Target resources | Include All resources. Exclude only STYRIMP |
| Client apps | All (leave Configure at **No**) |
| Grant | Block access |
| Policy state | Report-only |

```json
{
  "displayName": "STYRIMP guests - block other resources",
  "state": "enabledForReportingButNotEnforced",
  "conditions": {
    "users": { "includeGroups": ["<GUEST-GROUP-OBJECT-ID>"] },
    "applications": {
      "includeApplications": ["All"],
      "excludeApplications": ["<SIGN-IN-APP-CLIENT-ID>"]
    },
    "clientAppTypes": ["all"]
  },
  "grantControls": { "operator": "OR", "builtInControls": ["block"] }
}
```

### STYRIMP guests - require MFA

| Setting | Value |
| --- | --- |
| Users | Include the portal guest group only |
| Target resources | Include only STYRIMP. No exclusions |
| Client apps | All (leave Configure at **No**) |
| Grant | Grant access. Select **Require multifactor authentication** only |
| Policy state | Report-only |

```json
{
  "displayName": "STYRIMP guests - require MFA",
  "state": "enabledForReportingButNotEnforced",
  "conditions": {
    "users": { "includeGroups": ["<GUEST-GROUP-OBJECT-ID>"] },
    "applications": {
      "includeApplications": ["<SIGN-IN-APP-CLIENT-ID>"],
      "excludeApplications": []
    },
    "clientAppTypes": ["all"]
  },
  "grantControls": { "operator": "OR", "builtInControls": ["mfa"] }
}
```

### STYRIMP guests - block legacy sign-in

| Setting | Value |
| --- | --- |
| Users | Include the portal guest group only |
| Target resources | Include All resources, including STYRIMP. No exclusions |
| Client apps | Configure **Yes**. Select **Exchange ActiveSync clients** and **Other clients** only |
| Grant | Block access |
| Policy state | Report-only |

```json
{
  "displayName": "STYRIMP guests - block legacy sign-in",
  "state": "enabledForReportingButNotEnforced",
  "conditions": {
    "users": { "includeGroups": ["<GUEST-GROUP-OBJECT-ID>"] },
    "applications": {
      "includeApplications": ["All"],
      "excludeApplications": []
    },
    "clientAppTypes": ["exchangeActiveSync", "other"]
  },
  "grantControls": { "operator": "OR", "builtInControls": ["block"] }
}
```

Follow the [legacy authentication guide](https://learn.microsoft.com/en-us/entra/identity/conditional-access/policy-block-legacy-authentication) to identify affected clients.

## Prepare the guest before sending the invitation

1. Decide where the guest completes MFA.
   - **In the customer's directory (recommended).** Open **Entra ID > External
     Identities > Cross-tenant access settings > Organizational settings**.
     Choose **Add organization** if the customer is missing. Select the link in
     its **Inbound access** column, then **Trust settings > Customize settings**.
     Select [Trust multifactor authentication from Microsoft Entra tenants](https://learn.microsoft.com/en-us/entra/external-id/cross-tenant-access-settings-b2b-collaboration)
     and save. This applies to **every guest from that customer and every app**
     in the partner directory, so get approval first. Keep the MFA policy.
     Trust changes [where MFA is completed](https://learn.microsoft.com/en-us/entra/external-id/authentication-conditional-access).
   - **In the partner directory.** Use a guest who has already registered MFA there.
     A new guest must first exist and accept the invitation, and registers under
     `https://mysignins.microsoft.com/security-info`. This page opens in the
     guest's **own** directory. The guest must switch to the partner directory
     with the organization menu before adding a method. The block policy can stop
     that registration. Until the guest joins the group, **no guest policy
     applies** and the guest can open every app that does not require assignment.
     Accept this only in a supervised session: create the guest as in step 2 but
     without the group, assign no app, complete invitation and registration,
     check that the method appears under the guest's **Authentication methods** in
     the partner directory, then add the group at once. If you cannot supervise this, stop. Never remove
     a guest from the group later to repair MFA.
2. Under **Users > New user > Invite external user**, [create the guest object](https://learn.microsoft.com/en-us/entra/external-id/add-users-administrator)
   if needed. Clear **Send invite message**. Check the identity, group memberships
   and roles. Add the guest to the portal guest group before assigning STYRIMP.
3. Under **Entra ID > Enterprise apps > All applications > STYRIMP > Users and groups**, first assign
   existing authorized operators so they keep access. In **Properties**, set
   [Assignment required?](https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/application-properties) to **Yes** and save. [Assign the guest directly](https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/assign-user-or-group-access-portal)
   to the minimum [customer role](API.md), for example `Customer.Viewer`.
   Global Administrators can open the app without an assignment. Users can no longer
   consent for themselves, so check that an administrator granted the app's permissions.
   Remove other app assignments, including those through groups. Never give
   a guest a partner or directory administrator role.
4. Turn on **Settings > Customer sign-in > New guests** in STYRIMP, otherwise the first sign-in is refused.
   Turn it off again once the guest has signed in. The guest keeps access.
   Send the test guest the [direct app link](https://learn.microsoft.com/en-us/entra/external-id/add-users-administrator) for redemption.
   Wait until enforcement and the checks below succeed before repeating these
   steps for customers. For each customer, verify group membership and assignment
   before sharing the link.

## Test, then enforce

[Report-only](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-report-only) does **not** prevent access. Use a fresh browser session.
In **Monitoring & health > Sign-in logs**, filter by the guest, open each event
and inspect **Report-only**. Check the actual resource and policy name.
Use [What If](https://learn.microsoft.com/en-us/entra/identity/conditional-access/what-if-tool) for both legacy client types, one app at a
time and with a device platform selected. A simulation covers
only the selected conditions. A missing event proves nothing.

| Check | Expected in report-only | Expected after enforcement |
| --- | --- | --- |
| Open STYRIMP in a browser | Other-resource block shows **Report-only: Not applied**. MFA shows **Report-only: Success** or **User action required** | Only the intended customer opens after MFA. Confirm MFA in sign-in details |
| Open another test resource in the partner directory | Other-resource block shows **Report-only: Failure** | Access blocked by that policy |
| Select Exchange ActiveSync and Other clients separately, for STYRIMP and another resource | Legacy block applies in each simulation | Legacy policy is On and blocks each case |
| Inspect directory visibility with the guest | Only the own profile is visible. No other users, no group names and no group members | The Entra, Azure and My Apps portals are blocked by the other-resource policy |
| Sign in as an authorized operator outside the group | Guest policies do not apply | Console opens |

Resolve unexpected results first. [Switch the policies to On](https://learn.microsoft.com/en-us/entra/identity/conditional-access/plan-conditional-access)
one at a time, starting with MFA, then legacy sign-in, then the other-resource
block. Save each change and repeat the checks. Inspect **Conditional Access**
in the logs after enforcement. Keep a dated record of the tenant, reviewer
and results. Recheck after changes.

## What these checks leave open

| Not checked | Review separately |
| --- | --- |
| Hidden group memberships | Ask group administrators to check restricted groups |
| Groups available through Privileged Identity Management (PIM) | Review memberships the guest could activate |
| Group ownership | Check groups the guest can manage |
| Azure roles | Review subscriptions and resource permissions |
| SharePoint and Teams sharing | Review sites, links, teams and channels |
| Apps with their own accounts | Review local accounts and sessions |

## End access or roll back

To stop one guest in STYRIMP, open **Settings > Customer sign-in**, choose the guest count
beside the customer, check the guest’s object ID and confirm **Suspend guest**. Even an open
session stops at the next request. Device operations the guest already started continue.
The customer and everyone else keep their access.
**Reinstate guest** lifts only that suspension. The customer must be active and outside recovery.

Suspending a guest here leaves their Entra account and access to other resources unchanged.
To end directory access, [disable the guest and revoke sessions](https://learn.microsoft.com/en-us/entra/identity/users/users-revoke-access) in Entra.
**Revoke sessions** does not end access that an application already has.
Remove the app assignment and remaining grants. Keep the block in place until
access has ended. Check existing sessions as well as a fresh sign-in.

To undo the pilot:

1. Turn off **New guests**, suspend the test guest in STYRIMP and disable that guest in Entra. Verify that
   access has stopped.
2. Check **every** member of the portal guest group. Continue only when the group
   has no enabled member. Otherwise turning off the block opens the partner
   directory to those guests.
3. Remove the test guest's app assignment, then its group membership.
4. Return the three policies to report-only in this order: other-resource block,
   legacy sign-in, MFA. When you no longer need them, turn them off and delete
   them and the empty group.
5. Restore the previous app settings only after checking who would gain access.
   Restore only the tenant settings and trust you changed, with their owners' approval.
6. Retest operator access and confirm the guest still cannot sign in.
