using System.Windows;
using System.Windows.Controls;
using Pim.Client.App;
using Xunit;
using WpfButton = System.Windows.Controls.Button;
using WpfProgressBar = System.Windows.Controls.ProgressBar;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class PimFeedbackPanelTests(WpfApplicationFixture wpf)
{
    [Fact]
    public void LoadingSuccessErrorRetryAndEmptyTransitionsRemainAccessible()
    {
        wpf.Run(() =>
        {
            var panel = new PimFeedbackPanel
            {
                State = PimFeedbackState.Loading,
                Message = "正在读取记录…",
            };
            var progress = Assert.IsType<WpfProgressBar>(panel.FindName("LoadingIndicator"));
            var retry = Assert.IsType<WpfButton>(panel.FindName("ActionButton"));

            Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
                System.Windows.Automation.AutomationProperties.GetLiveSetting(panel));
            Assert.Equal(Visibility.Visible, progress.Visibility);
            Assert.Equal(Visibility.Collapsed, retry.Visibility);

            panel.State = PimFeedbackState.Ready;
            panel.Message = "已读取 3 条记录。";
            Assert.Equal(Visibility.Collapsed, progress.Visibility);
            Assert.Equal("已读取 3 条记录。", panel.Message);

            var retryCount = 0;
            panel.ActionRequested += (_, _) =>
            {
                retryCount++;
                panel.State = PimFeedbackState.Loading;
                panel.Message = "正在重试读取…";
            };
            panel.State = PimFeedbackState.Error;
            panel.Message = "读取失败：文件访问被拒绝。";
            panel.Details = "检查本机存储权限后可以重试读取。";
            panel.ActionText = "重试读取";
            Assert.Equal(Visibility.Visible, retry.Visibility);
            Assert.True(retry.Focusable);
            Assert.True(retry.IsTabStop);
            Assert.Equal("重试读取", retry.Content);
            Assert.Equal("读取失败：文件访问被拒绝。", System.Windows.Automation.AutomationProperties.GetName(panel));
            Assert.Equal("重试读取", System.Windows.Automation.AutomationProperties.GetName(retry));
            var details = Assert.IsType<TextBlock>(panel.FindName("DetailsText"));
            Assert.Equal(Visibility.Visible, details.Visibility);

            retry.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
            Assert.Equal(1, retryCount);
            Assert.Equal(PimFeedbackState.Loading, panel.State);
            Assert.Equal(Visibility.Visible, progress.Visibility);

            panel.State = PimFeedbackState.Empty;
            panel.Message = "所选范围暂无记录。";
            panel.Details = string.Empty;
            Assert.Equal(Visibility.Collapsed, progress.Visibility);
            Assert.Equal(Visibility.Collapsed, retry.Visibility);
            Assert.Equal("所选范围暂无记录。", panel.Message);
        });
    }
}
