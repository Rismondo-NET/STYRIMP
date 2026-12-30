# Retire guest accounts

From 0.4.21, customers can sign in only through their own organisation. A guest account cannot use the staff console, even with a partner role. [Prepare staff access before updating](INSTALL.md#before-updating-to-0421-or-later).

## Before updating, on 0.4.19 or 0.4.20

Guests can still sign in, so each person can move without losing access.

1. As a partner administrator, open **Settings > Customer sign-in** and choose **Review guests**. The number beside a customer lists only its guests. Note who still needs access.
2. Check that the customer’s tenant ID is correct. Set up [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md), turn on organisation sign-in for the customer and obtain consent from the customer’s administrator.
3. Ask each person to sign in at `/` with their organisation account. Under **Manage access**, verify who requested access and assign a role. To keep the same record, choose **Existing guest of** followed by the customer’s name and select the person. A name or email address alone cannot confirm a match. Approval ends guest sign-in for that record. If the guest is suspended, reinstate them first to keep the record, or choose **New person**. You can no longer reinstate a guest after the update.
4. Ask the person to confirm that they see their own customer and services with the organisation account. Then turn off **New guests** and update.

## After updating to 0.4.21 or later

1. Open **Settings > Customer sign-in > Former guest accounts**. The list appears only when there are records to review. Filter by customer and check object IDs. The next step describes the customer’s setup. A pending or approved account may belong to another person.
2. For anyone you have not moved yet, follow steps 2 and 3 above. The choice for keeping the record is now called **Continue an existing record**. Customer and home tenant must both match. If the record is suspended, approve without continuing it. The person has no access until a role is assigned.
3. Verify that each person can sign in and sees only their own customer and permitted services. Check existing approvals before making a new one. Previous requests and activity remain available.

## Clean up in Entra

Before removing anything, check staff access, group memberships and other apps or services that may still need the account. Manually remove the obsolete STYRIMP app assignment. Remove the guest from the directory only if no other use remains.

STYRIMP makes no changes in Entra. Guest sign-in cannot be turned back on from 0.4.21.
