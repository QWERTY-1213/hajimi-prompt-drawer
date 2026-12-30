using System.Windows;
using System.Windows.Controls;
using PromptDrawer.Models;
using PromptDrawer.Services;

namespace PromptDrawer.Views;

public partial class MobilePushWindow : Window
{
    private readonly LanPushServer _server;
    private readonly AppSettings _settings;
    private readonly Action _onSettingsSaved;

    public MobilePushWindow(LanPushServer server, AppSettings settings, Action onSettingsSaved)
    {
        InitializeComponent();
        _server = server;
        _settings = settings;
        _onSettingsSaved = onSettingsSaved;

        AutoCopyCheck.IsChecked = settings.AutoCopyIncomingMobile;
        FeishuWatchCheck.IsChecked = settings.WatchFeishuInbox;

        var ips = LanPushServer.GetCandidateLanIps();
        foreach (var ip in ips) IpCombo.Items.Add(ip);
        int activeIdx = ips.IndexOf(_server.BindIp);
        IpCombo.SelectedIndex = activeIdx >= 0 ? activeIdx : (IpCombo.Items.Count > 0 ? 0 : -1);

        RefreshServerUi();
    }

    private void RefreshServerUi()
    {
        if (!_server.IsRunning)
        {
            ToggleServerBtn.Content = "⚪ 已停止（点此启动）";
            UrlBox.Text = "服务未启动，点右侧按钮启动并生成会话随机口令";
            QrImage.Source = null;
            return;
        }

        ToggleServerBtn.Content = "🟢 接收中（点此停止）";
        var url = $"http://{_server.BindIp}:{_server.Port}/?t={_server.Token}";
        UrlBox.Text = url;

        try
        {
            QrImage.Source = QrCodeGenerator.RenderBitmap(url, pixelsPerModule: 6, quietZone: 3);
        }
        catch (Exception ex)
        {
            StatusHint.Text = $"生成二维码失败：{ex.Message}";
        }
    }

    private void IpCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var selectedIp = IpCombo.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(selectedIp) || selectedIp == _server.BindIp) return;

        if (_server.IsRunning)
        {
            bool ok = _server.Start(selectedIp, _settings.LanPort);
            StatusHint.Text = ok
                ? $"✓ 已切换到 {selectedIp}:{_server.Port} 并轮换会话随机口令"
                : $"⚠️ 无法在 {selectedIp} 启动监听（端口可能被占用）";
            RefreshServerUi();
        }
    }

    private void CopyUrlBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_server.IsRunning) return;
        bool ok = Win32Helper.TrySetClipboardText(UrlBox.Text);
        StatusHint.Text = ok ? "✓ 已复制手机直连地址到剪贴板！" : "⚠️ 剪贴板暂时被占用，请重试。";
    }

    private void ToggleServerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_server.IsRunning)
        {
            _server.Stop();
            StatusHint.Text = "已停止局域网快传服务，端口已释放。";
        }
        else
        {
            var ip = IpCombo.SelectedItem?.ToString() ?? "127.0.0.1";
            bool ok = _server.Start(ip, _settings.LanPort);
            StatusHint.Text = ok
                ? $"✓ 已在 {ip}:{_server.Port} 启动监听（已生成新安全口令）"
                : $"⚠️ 无法在 {ip} 绑定端口（{_settings.LanPort}–{_settings.LanPort + 14} 均不可用）";
        }
        RefreshServerUi();
    }

    private void OptChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.AutoCopyIncomingMobile = AutoCopyCheck.IsChecked == true;
        _settings.WatchFeishuInbox = FeishuWatchCheck.IsChecked == true;
        _onSettingsSaved();

        if (_settings.WatchFeishuInbox && string.IsNullOrWhiteSpace(_settings.FeishuInboxPath))
        {
            StatusHint.Text = "ℹ️ 已打开开关，但尚未配置 feishuInboxPath：请先在 data/settings.json 中填入本地 inbox.jsonl 路径并重启生效。";
        }
    }
}
