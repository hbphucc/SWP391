using System.ComponentModel.DataAnnotations;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.DTOs.User
{
    public class UpdateJudgeTypeRequest
    {
        /// <summary>Internal (faculty) or Guest; Unspecified clears the label.</summary>
        [EnumDataType(typeof(JudgeType))]
        public JudgeType JudgeType { get; set; }
    }
}
