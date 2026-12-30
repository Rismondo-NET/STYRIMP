# Retire guest accounts

From 0.4.21, customers can sign in only through their own organisation. A guest account cannot use the staff console, even with a partner role. [Prepare staff access before updating](INSTALL.md#before-updating-to-0421-or-later).

1. As a partner administrator, open **Settings > Customer sign-in > Former guest accounts**. The list appears only when there are records to review. Filter by customer and check object IDs. The next step describes the customer’s setup. A pending or approved account may belong to another person.
2. Check that the customer exists and the tenant ID is correct. Add missing customers through the console. Set up [STYRIMP - Customer Portal](APP-CUSTOMER-PORTAL.md), enable customer sign-in and obtain consent from the customer’s administrator.
3. Ask each person to sign in at `/` with their organisation account. Under **Manage access**, verify who requested access and assign a role. To keep the same record, choose **Continue an existing record** and explicitly select it. Customer and home tenant must both match. A name or email address alone cannot confirm a match. If the record is suspended, approve without continuing it.
4. Verify that the person can sign in and sees only their own customer and permitted services. Check existing approvals before making a new one. Previous requests and activity remain available.
5. Before removing anything in Entra, check staff access, group memberships and other apps or services that may still need the account. Manually remove the obsolete STYRIMP app assignment. Remove the guest from the directory only if no other use remains.

STYRIMP makes no changes in Entra. Guest sign-in cannot be turned back on in this release.
