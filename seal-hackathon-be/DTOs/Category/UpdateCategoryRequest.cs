using System.ComponentModel.DataAnnotations;

namespace SEAL.NET.DTOs.Category
{
    public class UpdateCategoryRequest
    {
        [Required, MaxLength(100)]
        public string CategoryName { get; set; } = string.Empty;

        [MaxLength(1000)]
        public string? Description { get; set; }
    }
}