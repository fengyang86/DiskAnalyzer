using System.Linq;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.ViewModels;
using Xunit;

namespace DiskAnalyzer.Tests.Cleaning;

public class ReportFailureGroupTests
{
    private static CleanResult Result(params string[] failedPaths) =>
        new(0, 0, failedPaths.Length, System.Array.Empty<string>(), failedPaths);

    [Fact]
    public void RetryFailed_ReplacesFailureGroupsInstance_SoBindingsRefresh()
    {
        // Paths that no longer exist: retry drops them from the failure list (nothing to retry).
        var missing = @"Z:\definitely-missing-fixture\" + System.Guid.NewGuid().ToString("N");
        var vm = new CleaningReportViewModel(Result(missing));

        var before = vm.FailureGroups;
        vm.RetryFailedCommand.Execute(null);
        var after = vm.FailureGroups;

        Assert.NotSame(before, after);
        Assert.Empty(after);
        Assert.False(vm.HasFailures);
        Assert.Contains("已不存在", vm.RetryStatus);
    }

    [Fact]
    public void RetryFailed_NeverDeletesDriveRoot_AndReportsElevationHint()
    {
        var missing = @"Z:\definitely-missing-fixture\" + System.Guid.NewGuid().ToString("N");
        var vm = new CleaningReportViewModel(Result(@"C:\", missing));

        vm.RetryFailedCommand.Execute(null);

        // The drive root must survive and stay in the report for an elevated retry;
        // the missing path needs no action and is dropped from the failure list.
        Assert.True(System.IO.Directory.Exists(@"C:\"));
        var allPaths = vm.FailureGroups.SelectMany(g => g.Paths).ToList();
        Assert.Contains(@"C:\", allPaths);
        Assert.DoesNotContain(missing, allPaths);
        Assert.Contains("管理员", vm.RetryStatus);
    }

    [Fact]
    public void FailureGroups_ClassifiesMissingAndBlocked()
    {
        var missing = @"Z:\definitely-missing-fixture\" + System.Guid.NewGuid().ToString("N");
        var vm = new CleaningReportViewModel(Result(@"C:\", missing));

        var blocked = vm.FailureGroups.Single(g => g.IsBlocked);
        var gone = vm.FailureGroups.Single(g => g.IsMissing);
        Assert.Contains(@"C:\", blocked.Paths);
        Assert.Contains(missing, gone.Paths);
        Assert.Equal(2, vm.FailedCount);
    }
}
