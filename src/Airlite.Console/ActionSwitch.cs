using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace AirLite.Gui;

/// <summary>
/// 点了就要叫 Guard 做事的开关（反代总开关、账号启用）。处理写在 <see cref="System.Windows.Controls.Primitives.ButtonBase.Click"/> 上，
/// 这样界面重画时改 IsChecked 不会误触发。
/// 普通 CheckBox 的读屏/自动化“切换”（UIA Toggle）只改勾选外观、不触发 Click，也绕过锁：开关看着变了，实际没开也没关，
/// 下一轮刷新又弹回去。这里让自动化切换和鼠标、空格走同一条路：锁住就抖一下说原因，否则等同点一下。
/// </summary>
internal sealed class ActionSwitch : CheckBox
{
    /// <summary>自动化“切换”：和点一下完全一样。</summary>
    internal void ToggleLikeClick()
    {
        if (!IsEnabled)
        {
            throw new ElementNotEnabledException();
        }

        if (!Interact.Refuse(this))
        {
            OnClick(); // 切换勾选并触发 Click
        }
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>读屏用的对等体：切换转给 <see cref="ToggleLikeClick"/>。</summary>
    /// <param name="owner">开关。</param>
    private sealed class Peer(ActionSwitch owner) : CheckBoxAutomationPeer(owner), IToggleProvider
    {
        /// <inheritdoc />
        ToggleState IToggleProvider.ToggleState => owner.IsChecked switch
        {
            true => ToggleState.On,
            false => ToggleState.Off,
            _ => ToggleState.Indeterminate,
        };

        /// <inheritdoc />
        void IToggleProvider.Toggle() => owner.ToggleLikeClick();
    }
}
