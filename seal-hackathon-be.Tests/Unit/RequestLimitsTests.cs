using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Score;

namespace SEAL.NET.Tests.Unit;

/// <summary>
/// Text longer than its column fails inside the database and reaches the user as a
/// 500. These checks cover request bodies added later too.
/// </summary>
public class RequestLimitsTests
{
    private static readonly PropertyInfo[] RequestProperties = typeof(ApplicationDbContext).Assembly.GetTypes()
        .Where(t => t.Namespace?.StartsWith("SEAL.NET.DTOs") == true
            && (t.Name.EndsWith("Request") || t == typeof(SaveCriterionScoreDto)))
        .SelectMany(t => t.GetProperties())
        .ToArray();

    private static string NameOf(PropertyInfo p) => $"{p.DeclaringType!.Name}.{p.Name}";

    private static int? LimitOf(PropertyInfo p) =>
        p.GetCustomAttribute<MaxLengthAttribute>()?.Length
        ?? p.GetCustomAttribute<StringLengthAttribute>()?.MaximumLength;

    [Fact]
    public void Every_text_field_has_a_length_limit()
    {
        var unlimited = RequestProperties
            .Where(p => p.PropertyType == typeof(string)
                && LimitOf(p) == null
                && p.GetCustomAttribute<RegularExpressionAttribute>() == null)
            .Select(NameOf);

        Assert.Empty(unlimited);
    }

    [Fact]
    public void No_limit_is_longer_than_the_column_of_the_same_name()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql("Host=unused").Options;
        using var db = new ApplicationDbContext(options);
        var columns = db.Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties())
            .Where(p => p.ClrType == typeof(string) && p.GetMaxLength() != null)
            .GroupBy(p => p.Name)
            .ToDictionary(g => g.Key, g => g.Max(p => p.GetMaxLength()!.Value));

        var tooLong = RequestProperties
            .Where(p => p.PropertyType == typeof(string)
                && columns.TryGetValue(p.Name, out var column) && LimitOf(p) > column)
            .Select(NameOf);

        Assert.Empty(tooLong);
    }

    [Fact]
    public void Every_enum_field_refuses_undefined_values()
    {
        var missing = RequestProperties
            .Where(p => (Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType).IsEnum
                && p.GetCustomAttribute<EnumDataTypeAttribute>() == null)
            .Select(NameOf);

        Assert.Empty(missing);
    }
}
