using Microsoft.EntityFrameworkCore;

namespace LoginBackend.model;

public class UserDatabase : DbContext
{
    
    public UserDatabase(DbContextOptions<UserDatabase> options) : base(options) { }
    
    public DbSet<User> Users { get; set; }
    
    public DbSet<UserSession> UserSessions => Set<UserSession>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Activity> Activities => Set<Activity>();

    public DbSet<ActivityDeletion> ActivityDeletions => Set<ActivityDeletion>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<UserSession>(session =>
        {
            session.HasKey(x => x.Id);
            session.Property(x => x.Id).ValueGeneratedNever();
            session.HasIndex(x => x.AccessTokenHash).IsUnique();
            session.HasIndex(x => x.UserId);
            session.HasOne(x => x.User)
                .WithMany(u => u.Sessions)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<RefreshToken>(token =>
        {
            token.HasKey(x => x.Id);
            token.Property(x => x.Id).ValueGeneratedNever();
            token.HasIndex(x => x.TokenHash).IsUnique();
            token.HasIndex(x => x.SessionId);
            token.HasOne(x => x.Session)
                .WithMany(s => s.RefreshTokens)
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Activity>(activity =>
        {
            activity.ToTable("activities", table => table.ExcludeFromMigrations());
            activity.HasKey(x => x.Key);
            activity.Property(x => x.Key).HasColumnName("activity_id").UseIdentityByDefaultColumn();
            activity.Property(x => x.OwnerId).HasColumnName("owner_id");
            activity.Property(x => x.Id).HasColumnName("client_activity_id");
            activity.Property(x => x.StartedAt).HasColumnName("started_at");
            activity.Property(x => x.DurationMs).HasColumnName("duration_ms");
            activity.Property(x => x.Archived).HasColumnName("archived");
            activity.Property(x => x.ActiveDurationMs).HasColumnName("active_duration_ms");
            activity.Property(x => x.DistanceMeters).HasColumnName("distance_meters");
            activity.Property(x => x.ChangeSeq).HasColumnName("change_seq")
                .ValueGeneratedOnAdd().HasDefaultValueSql("nextval('activity_change_seq')");
            activity.Property(x => x.MetadataJson).HasColumnName("metadata").HasColumnType("jsonb");
            activity.HasMany(x => x.Points).WithOne().HasForeignKey(x => x.ActivityId);
        });
        builder.Entity<ActivityPoint>(point =>
        {
            point.ToTable("activity_points", table => table.ExcludeFromMigrations());
            point.HasKey(x => new { x.ActivityId, x.SampleIndex });
            point.Property(x => x.ActivityId).HasColumnName("activity_id");
            point.Property(x => x.SampleIndex).HasColumnName("sample_index");
            point.Property(x => x.ElapsedMs).HasColumnName("elapsed_ms");
            point.Property(x => x.Position).HasColumnName("position").HasColumnType("geometry(Point,4326)");
            point.Property(x => x.Altitude).HasColumnName("altitude");
            point.Property(x => x.VerticalAccuracy).HasColumnName("vertical_accuracy");
            point.Property(x => x.Speed).HasColumnName("speed");
            point.Property(x => x.Segment).HasColumnName("segment");
        });
        builder.Entity<ActivityDeletion>(deletion =>
        {
            deletion.ToTable("activity_deletions", table => table.ExcludeFromMigrations());
            deletion.HasKey(x => new { x.OwnerId, x.Id });
            deletion.Property(x => x.OwnerId).HasColumnName("owner_id");
            deletion.Property(x => x.Id).HasColumnName("client_activity_id");
            deletion.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            deletion.Property(x => x.ChangeSeq).HasColumnName("change_seq")
                .ValueGeneratedOnAdd().HasDefaultValueSql("nextval('activity_change_seq')");
        });
    }

}