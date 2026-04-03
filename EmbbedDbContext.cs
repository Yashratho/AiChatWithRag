using Microsoft.EntityFrameworkCore;

namespace LearnEmbbedingAPI
{
    public class EmbbedDbContext : DbContext

    {
        public EmbbedDbContext(DbContextOptions<EmbbedDbContext> options) : base(options)
        {
        }
        public DbSet<PdfDocuments> PdfDocuments => Set<PdfDocuments>();
        public DbSet<PdfChunk> PdfChunks => Set<PdfChunk>();

    }
    }

