namespace LearnEmbbedingAPI
{
 

    public class PdfChunk
    {
        public int Id { get; set; }
        public int PdfDocumentId { get; set; }
        public PdfDocuments PdfDocument { get; set; } = null!;
        public int ChunkIndex { get; set; }
        public string Text { get; set; } = "";
        public string EmbeddingJson { get; set; } = "";
    }
}
