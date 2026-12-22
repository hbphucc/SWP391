using SEAL.NET.Services.Common;

namespace SEAL.NET.Tests.Unit;

/// <summary>Expected values below were worked out by hand, not copied from the code's output.</summary>
public class KrippendorffAlphaTests
{
    private static double? Compute(params double[][] units) => KrippendorffAlpha.ComputeInterval(units);

    [Fact]
    public void Judges_who_always_agree_score_exactly_one()
    {
        Assert.Equal(1.0, Compute([3, 3], [7, 7], [9, 9])!.Value, 10);
    }

    [Fact]
    public void Two_judges_match_the_hand_worked_value()
    {
        // Do = (2 + 2) / 4 = 1;  De = 40 / 12 = 10/3;  alpha = 1 - 3/10.
        Assert.Equal(0.7, Compute([1, 2], [3, 4])!.Value, 10);
    }

    [Fact]
    public void Units_with_different_numbers_of_judges_are_weighted_correctly()
    {
        // Do = (4/2 + 2/1) / 5 = 0.8;  De = 132 / 20 = 6.6.
        Assert.Equal(1 - (0.8 / 6.6), Compute([1, 1, 2], [4, 5])!.Value, 10);
    }

    [Fact]
    public void Systematic_disagreement_goes_below_zero()
    {
        // Do = 100;  De = 800 / 12;  alpha = -0.5.
        Assert.Equal(-0.5, Compute([0, 10], [10, 0])!.Value, 10);
    }

    [Fact]
    public void Units_scored_by_one_judge_do_not_change_the_result()
    {
        Assert.Equal(Compute([1, 2], [3, 4]), Compute([1, 2], [100], [3, 4]));
    }

    [Fact]
    public void Alpha_is_undefined_when_there_is_too_little_data_or_no_variance()
    {
        Assert.Null(Compute());
        Assert.Null(Compute([1, 2]));
        Assert.Null(Compute([5, 5], [5, 5]));
    }
}
