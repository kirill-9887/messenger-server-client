using Messenger.Server.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Messenger.Server.Data.Configs
{
    public class ContactConfiguration : IEntityTypeConfiguration<Contact>
    {
        public void Configure(EntityTypeBuilder<Contact> builder)
        {
            builder.HasKey(c => c.Id);

            builder.HasIndex(c => new { c.RequesterId, c.AddresseeId })
                .IsUnique();

            builder.HasOne(c => c.Requester)
                .WithMany(u => u.OutContactRequests)
                .HasForeignKey(c => c.RequesterId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasOne(c => c.Addressee)
                .WithMany(u => u.InContactRequests)
                .HasForeignKey(c => c.AddresseeId)
                .OnDelete(DeleteBehavior.Restrict);
        }
    }
}
