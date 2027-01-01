using Microsoft.EntityFrameworkCore;
using PackCall.Core.Entities;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure.Journaling;

namespace PackCall.Infrastructure
{
    /// <summary>Предоставляет доступ EF Core к схеме PostgreSQL PackCall: кампании, контакты, доставки и журнал.</summary>
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
        {
        }

        public DbSet<Campaign> Campaigns { get; set; } = null!;
        public DbSet<Contact> Contacts { get; set; } = null!;
        public DbSet<ContactChannel> ContactChannels => Set<ContactChannel>();
        public DbSet<TelegramRegistrationSession> TelegramRegistrationSessions => Set<TelegramRegistrationSession>();
        public DbSet<TelegramBotUpdateOffset> TelegramBotUpdateOffsets => Set<TelegramBotUpdateOffset>();
        public DbSet<CampaignContact> CampaignContacts => Set<CampaignContact>();
        public DbSet<CampaignChannel> CampaignChannels => Set<CampaignChannel>();
        public DbSet<Delivery> Deliveries { get; set; } = null!;
        internal DbSet<DeliveryStatusJournalRecord> DeliveryStatusJournal => Set<DeliveryStatusJournalRecord>();

        /// <summary>Настраивает сопоставление сущностей, индексы и служебные таблицы схемы PostgreSQL.</summary>
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("TelegramBotQuota", entity =>
            {
                entity.ToTable("telegram_bot_quotas");
                entity.IndexerProperty<long>("bot_id").ValueGeneratedNever();
                entity.IndexerProperty<DateTime>("next_request_at");
                entity.IndexerProperty<DateTime?>("limited_until");
                entity.IndexerProperty<int>("consecutive_failures").HasDefaultValue(0);
                entity.IndexerProperty<int>("circuit_step").HasDefaultValue(0);
                entity.IndexerProperty<DateTime?>("circuit_open_until");
                entity.IndexerProperty<Guid?>("probe_id");
                entity.IndexerProperty<DateTime?>("probe_expires_at");
                entity.IndexerProperty<bool>("missing_retry_after").HasDefaultValue(false);
                entity.HasKey("bot_id");
            });

            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("OperatorRouteQuota", entity =>
            {
                entity.ToTable("operator_route_quotas");
                entity.IndexerProperty<string>("channel").HasMaxLength(32);
                entity.IndexerProperty<string>("operator").HasMaxLength(64);
                entity.IndexerProperty<long>("quota_id");
                entity.HasKey("channel", "operator");
            });

            // Маркер окружения БД: одна строка, пишет только Migrator, хосты сверяют до доступа к очереди.
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("PackCallEnvironmentMarker", entity =>
            {
                entity.ToTable("packcall_environment");
                entity.IndexerProperty<string>("environment").ValueGeneratedNever();
                entity.IndexerProperty<DateTime>("bound_at");
                entity.HasKey("environment");
            });

            // Маркер восстановления копии: пока сверка кампаний не завершена, хосты не запускаются.
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("PackCallRestorationState", entity =>
            {
                entity.ToTable("packcall_restoration_state");
                entity.IndexerProperty<int>("id").ValueGeneratedNever();
                entity.IndexerProperty<bool>("pending");
                entity.IndexerProperty<DateTime>("updated_at").HasColumnType("timestamp with time zone");
                entity.HasKey("id");
            });

            modelBuilder.Entity<TelegramRegistrationSession>(entity =>
            {
                entity.ToTable("telegram_registration_sessions");
                entity.HasKey(e => new { e.BotId, e.ChatId }).HasName("pk_telegram_registration_sessions");
                entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
                entity.Property(e => e.BotId).HasColumnName("bot_id").ValueGeneratedNever();
                entity.Property(e => e.ChatId).HasColumnName("chat_id").ValueGeneratedNever();
                entity.Property(e => e.Email).HasColumnName("email").HasMaxLength(255);
                entity.Property(e => e.CodeSalt).HasColumnName("code_salt");
                entity.Property(e => e.CodeExpiresAt).HasColumnName("code_expires_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.CodeAttempts).HasColumnName("code_attempts").HasDefaultValue(0);
                entity.Property(e => e.CodeSentAt).HasColumnName("code_sent_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.ContactId).HasColumnName("contact_id");
                entity.Property(e => e.ConfirmedAt).HasColumnName("confirmed_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.UnsubscribedAt).HasColumnName("unsubscribed_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamp with time zone");
                entity.HasIndex(e => e.ContactId).HasDatabaseName("ix_telegram_registration_sessions_contact");
            });

            modelBuilder.Entity<TelegramBotUpdateOffset>(entity =>
            {
                entity.ToTable("telegram_bot_update_offsets");
                entity.HasKey(e => e.BotId).HasName("pk_telegram_bot_update_offsets");
                entity.Property(e => e.BotId).HasColumnName("bot_id").ValueGeneratedNever();
                entity.Property(e => e.LastUpdateId).HasColumnName("last_update_id");
                entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamp with time zone");
            });

            // Сопоставление кампании с таблицей
            modelBuilder.Entity<Campaign>(entity =>
            {
                entity.ToTable("campaigns", table => table.HasCheckConstraint("ck_campaigns_telegram_budget",
                    "telegram_reserved_stars >= 0 AND telegram_reserved_stars <= telegram_budget_stars"));
                entity.HasKey(e => e.Id).HasName("pk_campaigns_id");
                entity.Property(e => e.Id).HasColumnName("id");
                entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(255);
                entity.Property(e => e.MessageText).HasColumnName("message_text").HasColumnType("text");
                entity.Property(e => e.Status).HasColumnName("status").IsRequired();
                entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.StartedAt).HasColumnName("started_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.CompletedAt).HasColumnName("completed_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.ParentCampaignId).HasColumnName("parent_campaign_id");
                entity.Property(e => e.RootCampaignId).HasColumnName("root_campaign_id");
                entity.HasOne<Campaign>().WithMany().HasForeignKey(e => e.ParentCampaignId).OnDelete(DeleteBehavior.Restrict);
                entity.Property(e => e.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(255);
                entity.Property(e => e.IdempotencyFingerprint).HasColumnName("idempotency_fingerprint").HasMaxLength(64);
                entity.Property(e => e.TelegramBudgetStars).HasColumnName("telegram_budget_stars").HasPrecision(16, 1).HasDefaultValue(0m);
                entity.Property(e => e.TelegramReservedStars).HasColumnName("telegram_reserved_stars").HasPrecision(16, 1).HasDefaultValue(0m);
                entity.HasIndex(e => e.Status).HasDatabaseName("ix_campaigns_status");
                // Ключ живёт только пока существует кампания; удаление освобождает ключ.
                entity.HasIndex(e => e.IdempotencyKey).IsUnique().HasDatabaseName("ix_campaigns_idempotency_key")
                    .HasFilter("idempotency_key IS NOT NULL");

                // Для удобной пагинации и филтрации по времени создания.
                entity.HasIndex(e => e.CreatedAt).HasDatabaseName("ix_campaigns_created_at");
            });

            modelBuilder.Entity<Contact>(e => {
                e.ToTable("contacts"); e.HasKey(x => x.Id).HasName("pk_contacts_id");
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(255);
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            });
            modelBuilder.Entity<ContactChannel>(e => {
                e.ToTable("contact_channels"); e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.ContactId).HasColumnName("contact_id");
                e.Property(x => x.Channel).HasColumnName("channel").HasMaxLength(32);
                e.Property(x => x.Address).HasColumnName("address").HasMaxLength(255);
                e.HasOne(x => x.Contact).WithMany(x => x.Channels).HasForeignKey(x => x.ContactId);
                e.HasIndex(x => new { x.Channel, x.Address }).IsUnique().HasDatabaseName("ix_contact_channels_channel_address");
                e.HasIndex(x => new { x.ContactId, x.Channel }).IsUnique();
            });
            modelBuilder.Entity<Contact>().Navigation(x => x.Channels).UsePropertyAccessMode(PropertyAccessMode.Field);
            modelBuilder.Entity<CampaignContact>(e => {
                e.ToTable("campaign_contacts"); e.HasKey(x => new { x.CampaignId, x.ContactId });
                e.Property(x => x.CampaignId).HasColumnName("campaign_id"); e.Property(x => x.ContactId).HasColumnName("contact_id");
                e.HasOne<Campaign>().WithMany().HasForeignKey(x => x.CampaignId);
                e.HasOne<Contact>().WithMany().HasForeignKey(x => x.ContactId);
            });
            modelBuilder.Entity<CampaignChannel>(e => {
                e.ToTable("campaign_channels"); e.HasKey(x => new { x.CampaignId, x.Channel });
                e.Property(x => x.CampaignId).HasColumnName("campaign_id"); e.Property(x => x.Channel).HasColumnName("channel").HasMaxLength(32);
                e.Property(x => x.Operator).HasColumnName("operator").HasMaxLength(64);
                e.HasOne<Campaign>().WithMany().HasForeignKey(x => x.CampaignId);
            });

            // Сопоставление доставки с таблицей
            modelBuilder.Entity<Delivery>(entity =>
            {
                entity.ToTable("deliveries");
                entity.HasKey(e => e.Id).HasName("pk_deliveries_id");
                entity.Property(e => e.Id).HasColumnName("id");
                entity.Property(e => e.CampaignId).HasColumnName("campaign_id").IsRequired();
                entity.Property(e => e.ParentDeliveryId).HasColumnName("parent_delivery_id");
                entity.Property(e => e.RootDeliveryId).HasColumnName("root_delivery_id");
                entity.Property(e => e.AcceptedByDeliveryId).HasColumnName("accepted_by_delivery_id");
                entity.Property(e => e.AcceptedByCampaignId).HasColumnName("accepted_by_campaign_id");
                entity.Property(e => e.CancelledByDeliveryId).HasColumnName("cancelled_by_delivery_id");
                entity.Property(e => e.CancelledByCampaignId).HasColumnName("cancelled_by_campaign_id");
                entity.HasIndex(e => e.RootDeliveryId).IsUnique()
                    .HasDatabaseName("ux_deliveries_active_retry")
                    .HasFilter("root_delivery_id IS NOT NULL AND delivery_status IN (0, 1)");
                entity.Property(e => e.ContactId).HasColumnName("contact_id").IsRequired();
                entity.Property(e => e.AddressSnapshot).HasColumnName("address_snapshot").HasMaxLength(255);
                entity.Property(e => e.Channel).HasColumnName("channel").HasMaxLength(32).IsRequired();
                entity.Property(e => e.Operator).HasColumnName("operator").HasMaxLength(64);
                entity.HasOne<CampaignContact>().WithMany().HasForeignKey(e => new { e.CampaignId, e.ContactId });
                entity.HasOne<CampaignChannel>().WithMany().HasForeignKey(e => new { e.CampaignId, e.Channel });
                entity.Property(e => e.DeliveryStatus).HasColumnName("delivery_status").IsRequired();
                entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone").IsRequired();
                entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamp with time zone").IsRequired();
                entity.Property(e => e.CompletedAt).HasColumnName("completed_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.WorkerId).HasColumnName("worker_id").HasMaxLength(255);
                entity.Property(e => e.LockExpiresAt).HasColumnName("lock_expires_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.AttemptCount).HasColumnName("attempt_count").HasDefaultValue(0);
                entity.Property(e => e.UnknownCount).HasColumnName("unknown_count").HasDefaultValue(0);
                entity.Property(e => e.NextAttemptAt).HasColumnName("next_attempt_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.LastProgressAt).HasColumnName("last_progress_at").HasColumnType("timestamp with time zone");
                entity.Property(e => e.TransitionCount).HasColumnName("transition_count").HasDefaultValue(0);
                entity.Property(e => e.OutcomeCount).HasColumnName("outcome_count").HasDefaultValue(0);
                entity.HasOne(e => e.Campaign).WithMany(c => c.Deliveries).HasForeignKey(e => e.CampaignId).HasConstraintName("fk_deliveries_campaigns").OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(e => e.Contact).WithMany(r => r.Deliveries).HasForeignKey(e => e.ContactId).HasConstraintName("fk_deliveries_contacts").OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(e => new { e.CampaignId, e.ContactId, e.Channel }).HasDatabaseName("ix_deliveries_campaign_contact_channel").IsUnique();
                entity.HasIndex(e => e.DeliveryStatus).HasDatabaseName("ix_deliveries_status");
                entity.HasIndex(e => new { e.DeliveryStatus, e.Id }).HasDatabaseName("ix_deliveries_status_id");
                entity.HasIndex(e => new { e.DeliveryStatus, e.LockExpiresAt }).HasDatabaseName("ix_deliveries_status_lock_expires_at");
                entity.HasIndex(e => e.CreatedAt).HasDatabaseName("ix_deliveries_created_at");
            });

            modelBuilder.Entity<DeliveryStatusJournalRecord>(entity =>
            {
                entity.ToTable("delivery_status_journal");
                entity.HasKey(e => e.Id).HasName("pk_delivery_status_journal_id");
                entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
                entity.Property(e => e.CampaignId).HasColumnName("campaign_id").IsRequired();
                entity.Property(e => e.DeliveryId).HasColumnName("delivery_id").IsRequired();
                entity.Property(e => e.PreviousStatus).HasColumnName("previous_status").IsRequired();
                entity.Property(e => e.NewStatus).HasColumnName("new_status").IsRequired();
                entity.Property(e => e.WorkerId).HasColumnName("worker_id").HasMaxLength(255);
                entity.Property(e => e.OccurredAt).HasColumnName("occurred_at").HasColumnType("timestamp with time zone").IsRequired();
                entity.Property(e => e.OperatorResult).HasColumnName("operator_result").HasMaxLength(1000);
                entity.Property(e => e.TransitionNo).HasColumnName("transition_no");
                entity.Property(e => e.AttemptNo).HasColumnName("attempt_no");
                entity.HasIndex(e => new { e.CampaignId, e.OccurredAt })
                    .HasDatabaseName("ix_delivery_status_journal_campaign_occurred_at");
                entity.HasIndex(e => new { e.DeliveryId, e.OccurredAt })
                    .HasDatabaseName("ix_delivery_status_journal_delivery_occurred_at");
            });
        }
    }
}
