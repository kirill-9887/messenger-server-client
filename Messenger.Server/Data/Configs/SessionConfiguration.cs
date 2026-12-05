using Messenger.Server.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Messenger.Server.Data.Configs
{
    public class SessionConfiguration : IEntityTypeConfiguration<Session>
    {
        public void Configure(EntityTypeBuilder<Session> builder)
        {
            builder.HasKey(s => s.Id);

            builder.HasIndex(s => s.AccessToken)
                .IsUnique();

            builder.HasIndex(s => s.RefreshToken)
                .IsUnique();

            builder.Property(s => s.AccessToken)
                .IsRequired()
                .HasMaxLength(256);

            builder.Property(s => s.RefreshToken)
                .IsRequired()
                .HasMaxLength(256);

            builder.HasOne(s => s.User)
                .WithMany(u => u.Sessions)
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        }
    }
}
