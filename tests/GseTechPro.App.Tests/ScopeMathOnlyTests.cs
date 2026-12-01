using GseTechPro.App.ViewModels;
using GseTechPro.Data;
using GseTechPro.Devices;
using GseTechPro.Scope;
using Microsoft.UI.Xaml;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>"Show M only": hides the channel traces on screen while the channels keep capturing (simulator).</summary>
public sealed class ScopeMathOnlyTests
{
    [Fact]
    public async Task Show_M_only_hides_channel_traces_but_keeps_capturing_the_source()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"gse-scope-mathonly-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var data = new DataServices(new DatabaseOptions { DatabasePath = Path.Combine(dir, "gse.db") });
        await data.InitializeAsync();
        await using var vm = new MainShellViewModel(data, new DiagnosticAdapterFactory(), dispatcherQueue: null,
            scopeDeviceFactory: new ScopeDeviceFactory());
        await vm.ReloadDatabaseRecordsAsync();
        vm.SelectToolbarAction("Scope");
        await vm.WaitForScopePageLoadAsync();

        vm.ScopeChannel2.IsEnabled = true;
        await vm.StartScopeCaptureAsync();
        vm.SelectedScopeMathOperation = vm.ScopeMathOperations.Single(o => o.Operation == MathOperation.LowPass);
        vm.ScopeMathParameter = 20_000;

        // The switch does nothing while M is off.
        vm.IsScopeMathOnly = true;
        Assert.False(vm.AreScopeChannelTracesHidden);
        Assert.Equal(Visibility.Visible, vm.ScopeChannel1TraceVisibility);

        vm.IsScopeMathEnabled = true;
        await vm.RefreshScopeMathAsync();
        Assert.True(vm.AreScopeChannelTracesHidden);
        Assert.Equal(Visibility.Collapsed, vm.ScopeChannel1TraceVisibility);
        Assert.Equal(Visibility.Collapsed, vm.ScopeChannel2TraceVisibility);
        Assert.Equal(Visibility.Visible, vm.ScopeMathTraceVisibility);

        // Display only: channel A is still enabled and captured, so M still has its source.
        Assert.True(vm.ScopeChannel1.IsEnabled);
        Assert.NotEmpty(vm.ScopeChannel1RawPoints);

        // Stacked: only the M lane is left.
        vm.SelectedScopeViewLayout = vm.ScopeViewLayouts.Single(l => l.Layout == ScopeViewLayout.Stacked);
        Assert.Equal([ScopeViewLanes.MathLane], vm.ScopeViewLaneKeys);

        // Turning the switch off brings the channel traces and lanes back.
        vm.IsScopeMathOnly = false;
        Assert.Equal(Visibility.Visible, vm.ScopeChannel1TraceVisibility);
        Assert.Equal([1, 2, ScopeViewLanes.MathLane], vm.ScopeViewLaneKeys);
    }
}
