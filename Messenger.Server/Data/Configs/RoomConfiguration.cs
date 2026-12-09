using Messenger.Server.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Messenger.Server.Data.Configs
{
    public class RoomConfiguration : IEntityTypeConfiguration<Room>
    {
        public void Configure(EntityTypeBuilder<Room> builder)
        {
            builder.HasKey(r => r.Id);

            builder.Property(r => r.Status)
                .IsRequired();

            builder.Property(r => r.RequesterId)
                .IsRequired();

            builder.Property(r => r.AccepterId)
                .IsRequired();

            builder.HasIndex(r => r.RequesterId);
            builder.HasIndex(r => r.AccepterId);

            builder.Property(r => r.CipherAlgorithm)
                .IsRequired();

            builder.Property(r => r.CryptMode)
                .IsRequired();

            builder.Property(r => r.PaddingMode)
                .IsRequired();

            builder.Property(r => r.DhP)
                .HasMaxLength(2048);

            builder.Property(r => r.DhG)
                .HasMaxLength(2048);

            builder.Property(r => r.RequesterPublicKey)
                .HasMaxLength(2048);

            builder.Property(r => r.AccepterPublicKey)
                .HasMaxLength(2048);
        }
    }
}