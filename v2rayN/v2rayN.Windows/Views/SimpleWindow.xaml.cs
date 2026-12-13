using System.Windows.Media;

namespace v2rayN.Views;

public partial class SimpleWindow
{
    public SimpleWindow()
    {
        InitializeComponent();

        chkTun.Checked += async (_, _) => await SafeSetTunAsync(true);
        chkTun.Unchecked += async (_, _) => await SafeSetTunAsync(false);
        cmbRegion.SelectionChanged += async (_, _) =>
        {
            if (ViewModel != null && cmbRegion.SelectedValue is string region && region != ViewModel.Region)
            {
                await ViewModel.SetRegionAsync(region);
            }
        };
        cmbRouting.SelectionChanged += async (_, _) =>
        {
            if (ViewModel != null && cmbRouting.SelectedValue is string code && code != ViewModel.SimpleRouting)
            {
                await ViewModel.SetSimpleRoutingAsync(code);
            }
        };

        this.WhenActivated(disposables =>
        {
            this.OneWayBind(ViewModel, vm => vm.StatusText, v => v.txtStatus.Text).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.QualityText, v => v.txtQuality.Text).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.SelectedRemark, v => v.txtServer.Text).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.DelayText, v => v.txtDelay.Text).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.RegionOptions, v => v.cmbRegion.ItemsSource).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.Region, v => v.cmbRegion.SelectedValue).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.AvailableRoutings, v => v.cmbRouting.ItemsSource).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.SimpleRouting, v => v.cmbRouting.SelectedValue).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.TunEnabled, v => v.chkTun.IsChecked).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.LogLines, v => v.lstLog.ItemsSource).DisposeWith(disposables);
            this.OneWayBind(ViewModel, vm => vm.ErrorText, v => v.txtError.Text).DisposeWith(disposables);

            this.BindCommand(ViewModel, vm => vm.ToggleConnectCmd, v => v.btnConnect).DisposeWith(disposables);
            this.BindCommand(ViewModel, vm => vm.ExitSimpleModeCmd, v => v.btnBack).DisposeWith(disposables);
            ViewModel.ExitSimpleModeCmd.Subscribe(_ => Close()).DisposeWith(disposables);

            ViewModel.WhenAnyValue(v => v.IsBusy, v => v.IsRunning, (busy, running) => (busy, running))
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(t =>
                {
                    btnConnect.Content = t.running ? ResUI.SimpleDisconnect : ResUI.SimpleConnect;
                    txtHint.Text = t.busy
                        ? ResUI.SimpleStageWorking
                        : (t.running ? ResUI.SimpleTapToDisconnect : ResUI.SimpleTapToConnect);
                    dotStatus.Fill = t.busy
                        ? Brushes.DarkOrange
                        : (t.running ? Brushes.ForestGreen : Brushes.Gray);
                }).DisposeWith(disposables);
        });
    }

    private async Task SafeSetTunAsync(bool enabled)
    {
        if (ViewModel == null || ViewModel.TunEnabled == enabled)
        {
            return;
        }
        try
        {
            await ViewModel.SetTunEnabledAsync(enabled);
        }
        catch
        {
        }
    }
}
