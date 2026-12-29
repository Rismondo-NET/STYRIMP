# Restrict guest access to STYRIMP

Use this guide in the **partner directory**. The aim is to let customer guests
use STYRIMP with multifactor authentication (MFA), block other resources in
that directory and block legacy sign-in even to STYRIMP.

**STYRIMP does not check or change these settings today.** This guide follows
Microsoft documentation. No live tenant was used. A first sign-in can already
activate customer access. Use a test customer with no real data.

## Before you start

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
   Review the impact on other apps before changing this. Proceed only with
   **Enable enforcement**. Record who checked it and when. Repeat every 90 days.
2. Check **Conditional Access > Settings (Preview) > Global exclusions**.
   [Account onboarding and recovery (Preview)](https://learn.microsoft.com/en-us/entra/identity/conditional-access/policy-require-identity-verification) can exempt those requests
   from **all** policies targeting All resources across the tenant. User action
   policies still apply. Without the exemption, a block can interrupt setup.
   Do not turn it on to fix one guest. The preview identity verification journeys
   do not support B2B guests.
3. As User Administrator, open **External Identities > External collaboration settings**.
   Select **Guest user access is restricted to properties and memberships of
   their own directory objects** and save. This [directory visibility setting](https://learn.microsoft.com/en-us/entra/identity/users/users-restrict-guest-permissions)
   affects **every guest**, requires no extra licence and can disrupt Forms,
   Project Online, Viva Engage and Planner in SharePoint. Test those services
   first. Review Teams access and administrator roles separately.

## Create three policies

In [Entra ID > Conditional Access > Policies](https://learn.microsoft.com/en-us/entra/identity/conditional-access/plan-conditional-access), choose **New policy**
for each table. Leave other conditions, exclusions and session controls empty.
Use the [sign-in registration](INSTALL.md#two-separate-app-registrations), never
the Partner Center integration. Check the [target resources](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-cloud-apps),
[client types](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-conditions) and [grant controls](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-grant).

Alternatively, adapt these [Microsoft Graph policy bodies](https://learn.microsoft.com/en-us/graph/api/conditionalaccessroot-post-policies).
Replace the group placeholder with its object ID and the [application placeholder](https://learn.microsoft.com/en-us/graph/api/resources/conditionalaccessapplications)
with the sign-in app's client ID. Keep the [state](https://learn.microsoft.com/en-us/graph/api/resources/conditionalaccesspolicy) as shown.
Use one creation method only.

### STYRIMP guests - block other resources

| Setting | Value |
| --- | --- |
| Users | Include the portal guest group only |
| Target resources | Include All resources. Exclude only STYRIMP |
| Client apps | All (leave Configure off) |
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
| Client apps | All (leave Configure off) |
| Grant | Require multifactor authentication only |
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

1. Set up MFA first. For an approved customer, open **External Identities >
   Cross-tenant access settings > Organizational settings**. Select that customer,
   then **Inbound access > Trust settings**. Review and enable
   [trust for MFA from that organization](https://learn.microsoft.com/en-us/entra/external-id/cross-tenant-access-settings-b2b-collaboration) only if approved.
   Keep the MFA policy. Trust changes [where MFA is completed](https://learn.microsoft.com/en-us/entra/external-id/authentication-conditional-access).
   Otherwise use a guest who has already registered MFA in the partner directory.
   If a new guest needs local registration, arrange supervised setup before
   group membership, without portal assignment. If that cannot be done safely,
   stop. Never temporarily exempt the guest from the block.
2. Under **Users > New user > Invite external user**, [create the guest object](https://learn.microsoft.com/en-us/entra/external-id/add-users-administrator)
   if needed. Clear **Send invite message**. Check the identity, group memberships
   and roles. Add the prepared guest to the portal guest group.
3. Under **Enterprise applications > STYRIMP > Users and groups**, first assign
   existing authorized operators so they keep access. In **Properties**, set
   [Assignment required?](https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/application-properties) to **Yes** and save. [Assign the guest directly](https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/assign-user-or-group-access-portal)
   to the minimum [customer role](API.md), for example `Customer.Viewer`.
   Remove other app assignments, including those through groups. Never give
   a guest a partner or directory administrator role.
4. Send the test guest the [direct app link](https://learn.microsoft.com/en-us/entra/external-id/add-users-administrator) for redemption.
   Wait until enforcement and the checks below succeed before repeating these
   steps for customers. For each customer, verify group membership and assignment
   before sharing the link.

## Test, then enforce

[Report-only](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-conditional-access-report-only) does **not** prevent access. Use a fresh browser session.
In **Monitoring & health > Sign-in logs**, filter by the guest, open each event
and inspect **Report-only**. Check the actual resource and policy name.
Use [What If](https://learn.microsoft.com/en-us/entra/identity/conditional-access/what-if-tool) for both legacy client types. A simulation covers
only the selected conditions. A missing event proves nothing.

| Check | Expected in report-only | Expected after enforcement |
| --- | --- | --- |
| Open STYRIMP in a browser | Other-resource block not applied. MFA succeeds or requires action | Only the intended customer opens after MFA. Confirm MFA in sign-in details |
| Open another test resource in the partner directory | Other-resource block shows Failure | Access blocked by that policy |
| Select Exchange ActiveSync and Other clients separately, for STYRIMP and another resource | Legacy block applies in each simulation | Legacy policy is On and blocks each case |
| Inspect directory visibility with the guest | Only own object details and memberships visible | Same restriction |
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

To end access, [disable the guest and revoke sessions](https://learn.microsoft.com/en-us/entra/identity/users/users-revoke-access).
Remove the app assignment and remaining grants. Keep the block in place until
access has ended. Check existing sessions as well as a fresh sign-in.
Revocation can take time.

To undo the pilot, disable the test guest first and verify access has stopped.
Remove its assignment, then its group membership. Restore the previous app
settings only after checking who would gain access. Return the three pilot
policies to report-only in reverse order. Restore only the tenant settings and
trust you changed, with their owners' approval. Retest operator access and
confirm the guest still cannot sign in.
