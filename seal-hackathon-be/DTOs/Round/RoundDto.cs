namespace SEAL.NET.DTOs.Round
{
    public class RoundDto
    {
        public Guid RoundId { get; set; }
        public string RoundName { get; set; } = string.Empty;
        public int RoundOrder { get; set; }
        public int MaxTeamsAdvancing { get; set; }
        public DateTime? SubmissionDeadline { get; set; }
        public bool HasSubmissions { get; set; }
        public decimal? PassThreshold { get; set; }
        public bool IsCalibration { get; set; }
        public bool IsCompleted { get; set; }
        
        public Guid? PromptDocumentId { get; set; }
        public string? PromptFileName { get; set; }
    }
}
