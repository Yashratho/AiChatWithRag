namespace LearnEmbbedingAPI
{
    public class PdfDocuments
    {
        public int Id { get; set; }
        public string FileName { get; set; } = "";
        public string ContentType { get; set; } = "";
        public DateTime UploadedAtUtc { get; set; }
        public byte[] RawPdf { get; set; } = [];
        public List<PdfChunk> Chunks { get; set; } = new();
    }
}
