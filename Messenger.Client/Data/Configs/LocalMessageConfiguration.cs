using Messenger.Client.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Messenger.Client.Data.Configs
{
    public class LocalMessageConfiguration : IEntityTypeConfiguration<LocalMessage>
    {
        public void Configure(EntityTypeBuilder<LocalMessage> builder)
        {
            builder.HasKey(m => m.Id);

            builder.Property(m => m.Id)
                .ValueGeneratedNever();

            builder.Property(m => m.TextContent)
                .HasMaxLength(16 * 1024);

            builder.Property(m => m.FileName)
                .HasMaxLength(256);

            builder.Property(m => m.LocalFilePath)
                .HasMaxLength(1024);

            builder.HasIndex(m => new { m.RoomId, m.Timestamp });

            builder.HasOne(m => m.Room)
                .WithMany()
                .HasForeignKey(m => m.RoomId)
                .OnDelete(DeleteBehavior.Cascade);
        }
    }
}