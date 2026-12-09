using Messenger.Client.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Messenger.Client.Data.Configs
{
    public class LocalRoomConfiguration : IEntityTypeConfiguration<LocalRoom>
    {
        public void Configure(EntityTypeBuilder<LocalRoom> builder)
        {
            builder.HasKey(r => r.Id);

            builder.Property(r => r.Id)
                .ValueGeneratedNever();

            builder.Property(r => r.Login)
                .IsRequired()
                .HasMaxLength(64);

            builder.Property(r => r.CipherAlgorithm)
                .IsRequired();

            builder.Property(r => r.CryptMode)
                .IsRequired();

            builder.Property(r => r.PaddingMode)
                .IsRequired();

            builder.Property(r => r.Status)
                .IsRequired();

            builder.Property(r => r.IsConnected)
                .IsRequired();

            builder.Property(r => r.SessionKey)
                .HasMaxLength(256);

            builder.Property(r => r.PrivateKey)
                .HasMaxLength(2048);

            builder.Property(r => r.DhP)
                .HasMaxLength(2048);
        }
    }
}