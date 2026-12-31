using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.Core.Infrastructure;

public class PlatformDbContext(DbContextOptions<PlatformDbContext> options, AccessRecordStore? records = null) : DbContext(options)
{
    private readonly AccessCommit? access = records == null ? null : new(records);
    internal bool Recovering { get; set; }
    public AccessRecovery Access => new(this, records ?? throw new InvalidOperationException("Access storage is required."));

    protected override void OnConfiguring(DbContextOptionsBuilder builder)
    {
        if (access != null) builder.AddInterceptors(access);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        if (access != null && AccessCommit.ChangesAccess(this))
            throw new InvalidOperationException("Use SaveChangesAsync for customer access changes.");
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (Recovering || access == null || !AccessCommit.ChangesAccess(this))
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        await using var owned = Database.CurrentTransaction == null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        access.Count(Database.CurrentTransaction!.TransactionId);
        var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (owned != null) await owned.CommitAsync(cancellationToken);
        return count;
    }

    public DbSet<ChangeRequest> ChangeRequests => Set<ChangeRequest>();
    public DbSet<AccessState> AccessStates => Set<AccessState>();
    public DbSet<Webhook> Webhooks => Set<Webhook>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<CustomerIdentity> CustomerIdentities => Set<CustomerIdentity>();
    public DbSet<ChangeRequestExecution> ChangeRequestExecutions => Set<ChangeRequestExecution>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<FlytimpLink> FlytimpLinks => Set<FlytimpLink>();
    public DbSet<SilencedAlert> SilencedAlerts => Set<SilencedAlert>();
    public DbSet<LicenseFavourite> LicenseFavourites => Set<LicenseFavourite>();
    public DbSet<User> Users => Set<User>();
    // Legacy records include people returned to guest sign-in before the upgrade.
    public IQueryable<User> GuestUsers() => Users.Where(u => u.CustomerId != null &&
        !CustomerIdentities.Any(i => i.UserId == u.Id && (i.GuestKey == null || i.GuestBlocked)));

    public DbSet<UserRole> UserRoles => Set<UserRole>();
    // Check the same, approved organisation identity when queueing and claiming customer mail.
    public IQueryable<User> PortalRecipients() => Users.Where(u => u.CustomerId != null &&
        CustomerIdentities.Any(i => i.UserId == u.Id && i.CustomerId == u.CustomerId &&
            i.Status == IdentityState.Approved && u.HomeTenantId == i.TenantId.ToString() && u.EntraOid == i.ObjectId.ToString()));

    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<AutopilotBatch> AutopilotBatches => Set<AutopilotBatch>();
    public DbSet<AutopilotDevice> AutopilotDevices => Set<AutopilotDevice>();
    public DbSet<AutopilotPartnerCenterDevice> AutopilotPartnerCenterDevices => Set<AutopilotPartnerCenterDevice>();
    public DbSet<LicenseNoticeRecord> LicenseNotices => Set<LicenseNoticeRecord>();
    public DbSet<LicenseSubscription> LicenseSubscriptions => Set<LicenseSubscription>();
    public DbSet<LicenseSeatObservation> LicenseSeatObservations => Set<LicenseSeatObservation>();
    public DbSet<LicenseCommerceAction> LicenseCommerceActions => Set<LicenseCommerceAction>();
    public DbSet<NotificationSettings> NotificationSettings => Set<NotificationSettings>();
    public DbSet<NotificationDelivery> NotificationOutbox => Set<NotificationDelivery>();

    public DbSet<AzureCostSnapshot> AzureCostSnapshots => Set<AzureCostSnapshot>();
    public DbSet<AzureCost> AzureCosts => Set<AzureCost>();
    public DbSet<Quotation> Quotations => Set<Quotation>();
    public DbSet<BillingSettings> BillingSettings => Set<BillingSettings>();
    public DbSet<PriceListUpload> PriceListUploads => Set<PriceListUpload>();
    public DbSet<PriceListItem> PriceListItems => Set<PriceListItem>();

    public DbSet<CertificateCredential> CertificateCredentials => Set<CertificateCredential>();
    public DbSet<CertificateDeployment> CertificateDeployments => Set<CertificateDeployment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        Quotation.Configure(modelBuilder.Entity<Quotation>());
        ChangeRequestExecution.Configure(modelBuilder.Entity<ChangeRequestExecution>());
        LicenseNoticeRecord.Configure(modelBuilder.Entity<LicenseNoticeRecord>());
        modelBuilder.Entity<Customer>().Property(c => c.M365WritesEnabled).HasDefaultValue(false);

        modelBuilder.Entity<Webhook>(entity =>
        {
            entity.HasOne<Customer>().WithMany().HasForeignKey(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.Enabled).HasDefaultValue(false);
            entity.ToTable(tb => tb.HasCheckConstraint("ck_webhook_areas",
                "cardinality(areas) > 0 AND areas <@ ARRAY['requests','licenses','azure','devices','customers']::text[]"));
        });

        modelBuilder.Entity<WebhookDelivery>(entity =>
        {
            entity.HasOne<Webhook>().WithMany().HasForeignKey(e => e.WebhookId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AuditEvent>().WithMany().HasForeignKey(e => e.AuditEventId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.WebhookId, e.AuditEventId }).IsUnique();
            entity.HasIndex(e => e.NextAttemptAt).HasFilter("next_attempt_at IS NOT NULL");
        });

        modelBuilder.Entity<AuditEvent>().HasIndex(e => e.CustomerId).HasFilter("action = 'customer.suspended'")
            .HasDatabaseName("ix_audit_events_suspensions");

        modelBuilder.Entity<FlytimpLink>(entity =>
        {
            entity.HasOne<Customer>().WithOne().HasForeignKey<FlytimpLink>(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.ShowToCustomer).HasDefaultValue(false);
        });

        modelBuilder.Entity<CertificateCredential>(entity =>
        {
            entity.Property(e => e.Actions).HasDefaultValueSql("'{}'::text[]");
            entity.ToTable(tb => tb.HasCheckConstraint("ck_certificate_credential",
                "(can_read OR can_write OR cardinality(actions) > 0) AND octet_length(token_hash) = 32"));
        });
        modelBuilder.Entity<CertificateDeployment>(entity =>
        {
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.HasOne<CertificateCredential>().WithMany().HasForeignKey(e => e.CredentialId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => e.State).IsUnique().HasFilter("state = 'installing'")
                .HasDatabaseName("ux_certificate_installing");
            entity.ToTable(tb => tb.HasCheckConstraint("ck_certificate_state",
                "state IN ('installing', 'installed', 'restored', 'failed')"));
        });

        modelBuilder.Entity<AccessState>(entity =>
        {
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.ToTable(tb => tb.HasCheckConstraint("ck_access_state", "id = 1 AND counter >= 0"));
        });

        modelBuilder.Entity<ChangeRequest>(entity =>
        {
            entity.HasOne<Customer>().WithMany().HasForeignKey(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ChangeRequest>().WithMany().HasForeignKey(e => e.UndoOf).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.CustomerId, e.ClientKey }).IsUnique();
            entity.HasIndex(e => new { e.CustomerId, e.CreatedAt, e.Id });
            entity.HasIndex(e => new { e.CreatedAt, e.Id });
            entity.Property<string>("target").HasComputedColumnSql("""
                CASE
                  WHEN kind IN ('create_user','create_shared_mailbox') THEN 'create:' || lower(subject_address)
                  WHEN kind = 'create_distribution_group' THEN 'create:' || lower(container_address)
                  WHEN kind IN ('disable_user','enable_user') THEN 'login:' || lower(subject_address)
                  WHEN kind IN ('assign_license','remove_license') THEN 'license:' || lower(subject_address) || ':' || lower(product_id)
                  ELSE split_part(kind,'_',2) || ':' || split_part(kind,'_',3) || ':' || lower(container_address) || ':' || lower(subject_address)
                END
                """, stored: true);
            entity.HasIndex("CustomerId", "target").IsUnique().HasFilter("status IN ('pending','approved')");
            entity.ToTable(tb =>
            {
                tb.HasCheckConstraint("ck_change_kind", """
                    kind IN ('assign_license','remove_license','create_user','disable_user','enable_user',
                    'create_shared_mailbox','add_mailbox_member','remove_mailbox_member','create_distribution_group',
                    'add_group_member','remove_group_member','add_group_owner','remove_group_owner')
                    """);
                tb.HasCheckConstraint("ck_change_status", """
                    status IN ('pending','approved','completed','rejected','cancelled')
                    AND (status IN ('approved','completed','rejected')) = (decided_at IS NOT NULL)
                    AND (decided_by IS NULL) = (decided_at IS NULL)
                    AND (status = 'completed') = (completed_at IS NOT NULL)
                    AND (completed_by IS NULL) = (completed_at IS NULL)
                    AND (status = 'completed') = (cardinality(confirmed) > 0)
                    AND (status = 'rejected') = (reason IS NOT NULL) AND (reason IS NULL OR length(btrim(reason)) BETWEEN 1 AND 500)
                    """);
                tb.HasCheckConstraint("ck_change_fields", """
                    length(btrim(subject_address)) BETWEEN 1 AND 113 AND length(note) <= 500
                    AND (kind IN ('create_user','create_shared_mailbox')) = (subject_name IS NOT NULL)
                    AND length(btrim(subject_name)) BETWEEN 1 AND 120
                    AND (kind IN ('add_mailbox_member','remove_mailbox_member','create_distribution_group',
                        'add_group_member','remove_group_member','add_group_owner','remove_group_owner')) = (container_address IS NOT NULL)
                    AND length(btrim(container_address)) BETWEEN 1 AND 113 AND lower(container_address) <> lower(subject_address)
                    AND (kind = 'create_distribution_group') = (container_name IS NOT NULL)
                    AND length(btrim(container_name)) BETWEEN 1 AND 120
                    AND (kind IN ('assign_license','remove_license')) = (product_id IS NOT NULL)
                    AND (product_id IS NULL) = (product_title IS NULL)
                    AND length(btrim(product_id)) BETWEEN 1 AND 256 AND length(btrim(product_title)) > 0
                    """);
            });
        });

        modelBuilder.Entity<CustomerIdentity>(entity =>
        {
            entity.HasOne<Customer>().WithMany().HasForeignKey(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.MayRequestChanges).HasDefaultValue(false);
            entity.ToTable(tb => tb.HasCheckConstraint("ck_change_grant", "NOT may_request_changes OR status IN ('approved','suspended')"));
            entity.HasOne<User>().WithOne().HasForeignKey<CustomerIdentity>(e => e.UserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.DecidedBy).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.ObjectId }).IsUnique();
            entity.HasIndex(e => new { e.GuestKey, e.GuestHomeTenant }).IsUnique();
            entity.Property(e => e.Status).HasConversion(
                state => state.ToString().ToLowerInvariant(),
                value => Enum.Parse<Modules.CustomerIdentity.IdentityState>(value, true));
            entity.ToTable(tb =>
            {
                tb.HasCheckConstraint("ck_identity_status", "status IN ('pending','approved','suspended','revoked','rejected')");
                tb.HasCheckConstraint("ck_identity_user", "user_id IS NOT NULL OR status IN ('pending','rejected')");
                tb.HasCheckConstraint("ck_identity_role",
                    "(role IS NOT NULL) = (status IN ('approved','suspended')) AND " +
                    "role IN ('Customer.Viewer','Customer.DeviceOperator','Customer.LicenseManager','Customer.BillingReader','Customer.Admin')");
                tb.HasCheckConstraint("ck_identity_guest",
                    "(guest_key IS NULL AND guest_home_tenant IS NULL AND NOT guest_blocked) OR " +
                    "(guest_key IS NOT NULL AND guest_home_tenant IS NOT NULL AND user_id IS NOT NULL " +
                    "AND (guest_blocked OR status NOT IN ('approved','suspended')))");
            });
        });

        modelBuilder.Entity<Customer>(entity =>
        {
            entity.HasIndex(e => e.TenantId).IsUnique().HasDatabaseName("ix_customers_tenant_id");
            entity.Property(e => e.AccessHold).HasDefaultValue(false);
            entity.Property(e => e.PortalSignInEnabled).HasDefaultValue(false);
            entity.Property(e => e.AllowedModules).HasDefaultValue(new[] { "autopilot" });
            entity.Property(e => e.DisabledModules).HasDefaultValue(Array.Empty<string>());
            entity.Property(e => e.Tags).HasDefaultValue(Array.Empty<string>());
            entity.Property(e => e.AutopilotPartnerCenterSyncEnabled).HasDefaultValue(true);
            entity.Property(e => e.LicensesSyncEnabled).HasDefaultValue(true);
            entity.Property(e => e.LicensesCommerceMode).HasDefaultValue("self_service");
            entity.ToTable(tb => tb.HasCheckConstraint("ck_customers_licenses_commerce_mode",
                "\"licenses_commerce_mode\" IN ('view_only', 'self_service', 'approval_required')"));
        });

        modelBuilder.Entity<Customer>().ToTable(tb => tb.HasCheckConstraint(
            "ck_customers_markup", "billing_markup_percent BETWEEN 0 AND 1000"));

        modelBuilder.Entity<NotificationSettings>(entity =>
        {
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.CustomerEnabled).HasDefaultValue(false);
            entity.Property(e => e.BrandName).HasDefaultValue("");
            entity.Property(e => e.BrandColor).HasDefaultValue("");
            entity.Property(e => e.BrandFooter).HasDefaultValue("");
            entity.Property(e => e.RenewalLeadDays).HasDefaultValue(30);
            entity.Property(e => e.RenewalReminders).HasDefaultValue(false);
            entity.Property(e => e.ReturnWindowReminders).HasDefaultValue(false);
            entity.HasData(new NotificationSettings());
            entity.ToTable(tb =>
            {
                tb.HasCheckConstraint("ck_notification_brand_color", "brand_color = '' OR brand_color ~ '^#[0-9A-Fa-f]{6}$'");
                tb.HasCheckConstraint("ck_notification_settings", "id = 1 AND cardinality(recipients) <= 20");
                tb.HasCheckConstraint("ck_notification_lead", "renewal_lead_days BETWEEN 8 AND 60");
                tb.HasCheckConstraint("ck_notification_smtp", "smtp_port BETWEEN 1 AND 65535 AND " +
                    "(smtp_security = 'starttls' OR (smtp_security = 'none' AND smtp_username = ''))");
            });
        });

        modelBuilder.Entity<NotificationDelivery>(entity =>
        {
            entity.HasOne<LicenseCommerceAction>().WithMany().HasForeignKey(e => e.RequestId).OnDelete(DeleteBehavior.Cascade);
            // The partial index below cannot serve cascades and lookups by request alone.
            entity.HasIndex(e => e.RequestId);
            entity.HasIndex(e => new { e.RequestId, e.Reminder, e.Recipient }).IsUnique()
                .HasFilter("reminder IS NOT NULL").HasDatabaseName("ux_notification_reminder");
            entity.HasIndex(e => new { e.BatchId, e.Recipient }).IsUnique().HasDatabaseName("ux_notification_recipient");
            entity.HasIndex(e => e.DueAt).HasFilter("due_at IS NOT NULL").HasDatabaseName("ix_notification_due");
            entity.HasIndex(e => e.CreatedAt).HasDatabaseName("ix_notification_created");
            entity.ToTable(tb =>
            {
                tb.HasCheckConstraint("ck_notification_decision", "decision IN ('approved', 'rejected', 'completed')");
                tb.HasCheckConstraint("ck_notification_batch",
                    "(reminder IS NOT NULL AND decision IS NULL AND request_id IS NOT NULL) OR " +
                    "(decision IS NULL AND (request_id IS NULL OR batch_id = request_id)) OR " +
                    "(decision IS NOT NULL AND request_id IS NOT NULL AND batch_id <> request_id)");
                tb.HasCheckConstraint("ck_notification_status",
                    "(kind IS NULL AND status IN ('waiting', 'sending', 'sent', 'failed')) OR " +
                    "(kind IS NOT NULL AND status IN ('typed_waiting', 'typed_sending', 'typed_sent', 'typed_failed'))");
                tb.HasCheckConstraint("ck_notification_reminder",
                    "(kind IS DISTINCT FROM 'renewal_reminder' AND reminder IS NULL) OR " +
                    "(kind IS NOT DISTINCT FROM 'renewal_reminder' AND request_id IS NOT NULL AND decision IS NULL " +
                    "AND reminder IS NOT NULL AND reminder IN ('due_soon','last_day','due','needs_review'))");
            });
        });

        modelBuilder.Entity<Customer>().HasIndex(c => c.AccountingNumber).IsUnique();
        modelBuilder.Entity<AccountingConnection>(entity =>
        {
            entity.ToTable(t => t.HasCheckConstraint("ck_accounting_connection", "id = 1"));
            entity.Property(c => c.Enabled).HasDefaultValue(false);
            entity.HasData(new AccountingConnection());
        });
        modelBuilder.Entity<PartnerInvoiceSync>().HasData(new PartnerInvoiceSync());
        modelBuilder.Entity<PartnerInvoice>().HasIndex(x => x.InvoiceDate);
        modelBuilder.Entity<PartnerInvoiceLine>().HasOne<PartnerInvoice>().WithMany().HasForeignKey(x => x.InvoiceNumber);
        modelBuilder.Entity<PartnerInvoiceLine>().HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<AzureCostSync>().HasData(new AzureCostSync());
        modelBuilder.Entity<AzureCostOperation>().HasData(new AzureCostOperation { Period = "current" }, new AzureCostOperation { Period = "last" });
        modelBuilder.Entity<AzureCostSnapshot>().HasIndex(x => x.Month).IsUnique();
        modelBuilder.Entity<AzureCost>().HasOne<AzureCostSnapshot>().WithMany().HasForeignKey(x => x.SnapshotId);
        modelBuilder.Entity<AzureCost>().HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<BillingSettings>(entity =>
        {
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.HasData(new BillingSettings());
            entity.ToTable(tb =>
            {
                tb.HasCheckConstraint("ck_billing_singleton", "id = 1");
                tb.HasCheckConstraint("ck_billing_markup", "markup_percent BETWEEN 0 AND 1000");
            });
        });

        modelBuilder.Entity<PriceListUpload>(entity =>
        {
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.UploadedBy).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.Market, e.Month }).IsUnique().HasFilter("active")
                .HasDatabaseName("ux_price_list_active");
            entity.ToTable(tb => tb.HasCheckConstraint("ck_price_list_status",
                "status IN ('pending', 'completed', 'failed') AND (NOT active OR status = 'completed')"));
        });

        modelBuilder.Entity<PriceListItem>(entity =>
        {
            entity.HasOne<PriceListUpload>().WithMany().HasForeignKey(e => e.UploadId);
            entity.HasIndex(e => new { e.Market, e.ProductId, e.SkuId, e.TermDuration, e.BillingPlan,
                e.Segment, e.Currency, e.UploadId }).HasDatabaseName("ix_price_list_lookup");
            entity.HasIndex(e => new { e.UploadId, e.Currency }).HasDatabaseName("ix_price_list_currencies");
        });

        modelBuilder.Entity<SilencedAlert>(entity =>
        {
            entity.HasKey(e => new { e.UserId, e.AlertId });
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LicenseFavourite>(entity =>
        {
            entity.HasKey(e => new { e.UserId, e.CustomerId, e.ProductId, e.SkuId });
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Customer>().WithMany().HasForeignKey(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasIndex(e => new { e.EntraOid, e.HomeTenantId }).IsUnique().HasDatabaseName("ix_users_entra_oid_home_tenant_id");
        });

        modelBuilder.Entity<AutopilotBatch>(entity =>
        {
            entity.ToTable(tb => tb.HasCheckConstraint("ck_autopilot_batches_status",
                "status IN ('pending', 'validating', 'validated', 'validation_failed', 'importing', 'completed', 'failed')"));
        });

        modelBuilder.Entity<AutopilotDevice>(entity =>
        {
            entity.HasOne<AutopilotBatch>()
                .WithMany()
                .HasForeignKey(e => e.BatchId);
            entity.HasIndex(e => e.BatchId).HasDatabaseName("ix_autopilot_devices_batch_id");
            entity.HasIndex(e => e.HardwareHash).HasDatabaseName("ix_autopilot_devices_hardware_hash");
            entity.ToTable(tb => tb.HasCheckConstraint("ck_autopilot_devices_import_status",
                "import_status IN ('pending', 'submitted', 'success', 'failed')"));
        });

        modelBuilder.Entity<AutopilotPartnerCenterDevice>(entity =>
        {
            entity.HasOne<Customer>()
                .WithMany()
                .HasForeignKey(e => e.CustomerId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => e.CustomerId).HasDatabaseName("ix_autopilot_partner_center_devices_customer_id");
            entity.HasIndex(e => new { e.CustomerId, e.PartnerCenterDeviceId })
                .IsUnique()
                .HasDatabaseName("ix_autopilot_partner_center_devices_customer_id_partner_center_device_id");
            entity.HasIndex(e => e.HardwareHash).HasDatabaseName("ix_autopilot_partner_center_devices_hardware_hash");
        });

        modelBuilder.Entity<LicenseSeatObservation>(entity =>
        {
            entity.HasKey(e => new { e.CustomerId, e.Month });
            entity.HasOne<Customer>().WithMany().HasForeignKey(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LicenseSubscription>(entity =>
        {
            entity.HasOne<Customer>()
                .WithMany()
                .HasForeignKey(e => e.CustomerId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => e.CustomerId).HasDatabaseName("ix_license_subscriptions_customer_id");
            entity.HasIndex(e => new { e.CustomerId, e.PartnerCenterSubscriptionId })
                .IsUnique()
                .HasDatabaseName("ix_license_subscriptions_customer_id_partner_center_subscription_id");
        });

        modelBuilder.Entity<LicenseCommerceAction>(entity =>
        {
            entity.HasOne<Customer>()
                .WithMany()
                .HasForeignKey(e => e.CustomerId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(e => e.CreatedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(e => e.CustomerId).HasDatabaseName("ix_license_commerce_actions_customer_id");
            entity.HasIndex(e => e.Status).HasDatabaseName("ix_license_commerce_actions_status");
            entity.ToTable(tb =>
            {
                tb.HasCheckConstraint("ck_license_commerce_actions_action_type",
                    "\"action_type\" IN ('buy', 'change_quantity', 'suspend', 'reactivate', 'cancel', 'azure_plan_create', 'azure_subscription_create')");
                tb.HasCheckConstraint("ck_license_renewal", """
                    (renewal_date IS NULL AND renewal_seats IS NULL AND renewal_commitment_start IS NULL
                     AND renewal_review_at IS NULL AND renewal_review_reason IS NULL
                     AND status NOT IN ('renewal_pending','renewal_approved'))
                    OR (renewal_date IS NOT NULL AND renewal_seats IS NOT NULL AND renewal_seats > 0
                     AND renewal_commitment_start IS NOT NULL AND partner_center_subscription_id IS NOT NULL
                     AND (renewal_review_at IS NULL) = (renewal_review_reason IS NULL)
                     AND action_type IN ('change_quantity','cancel')
                     AND status IN ('renewal_pending','renewal_approved','executed','rejected','cancelled'))
                    """);
                tb.HasCheckConstraint("ck_license_commerce_actions_status",
                    "\"status\" IN ('draft', 'pending_confirmation', 'blocked_provider_writes_disabled', 'pending_approval', 'approved', 'rejected', 'executing', 'executed', 'failed', 'cancelled', 'renewal_pending', 'renewal_approved')");
            });
        });
    }
}
