using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SideWidget.Core;

namespace SideWidget.App;

public sealed partial class MainWindow
{
    readonly CodexQuotaView codexQuotaView=new(){Visibility=Visibility.Collapsed};
    readonly CodexQuotaView antigravityQuotaView=new(){Visibility=Visibility.Collapsed,Label="Antigravity",UseTealAccent=true};
    readonly StackPanel quotaRow=new(){Orientation=Orientation.Horizontal,Spacing=6,VerticalAlignment=VerticalAlignment.Center};
    CodexQuotaIndicator? codexQuota;
    CodexQuotaIndicator? antigravityQuota;
    void InitializeCodexHeader()
    {
        quotaRow.Children.Add(codexQuotaView);
        quotaRow.Children.Add(antigravityQuotaView);
        Grid.SetColumn(quotaRow,2);
        quotaRow.HorizontalAlignment=HorizontalAlignment.Left;
        quotaRow.Margin=new Thickness(8,0,0,0);
        header.Children.Add(quotaRow);
    }
    void UpdateCodexHeader()
    {
        var next=controller.ReadCompactCodexQuota();
        var nextAgRaw=controller.ReadCompactAntigravityQuota();
        var nextAg=nextAgRaw is null?null:new CodexQuotaIndicator(nextAgRaw.WeeklyRemaining,nextAgRaw.FiveHourRemaining);
        var widthChanged=(codexQuota is null)!=(next is null)||(antigravityQuota is null)!=(nextAg is null);
        codexQuota=next;
        antigravityQuota=nextAg;
        var collapsed=motion.State==PanelState.Collapsed;
        var codexVisible=next is not null&&collapsed;
        var agVisible=nextAg is not null&&collapsed;
        codexQuotaView.Update(next,currentLightTheme==true);
        codexQuotaView.Visibility=codexVisible?Visibility.Visible:Visibility.Collapsed;
        antigravityQuotaView.Update(nextAg,currentLightTheme==true);
        antigravityQuotaView.Visibility=agVisible?Visibility.Visible:Visibility.Collapsed;
        if(codexVisible||agVisible)
        {
            var parts=new List<string>{"SideWidget",clock.Text};
            if(codexVisible)parts.Add(CodexQuotaView.Description(next!,"Codex"));
            if(agVisible)parts.Add(CodexQuotaView.Description(nextAg!,"Antigravity"));
            AutomationProperties.SetName(header,string.Join(", ",parts));
        }
        if(widthChanged&&clockOnlyHeader&&!compactHidden)ApplyGeometry();
    }
}
