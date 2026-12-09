using System.Windows.Controls;

namespace QwenPlayground.App.Views;

/// <summary>
/// Панель QCP-модулей — отдельный UserControl (паттерн ShelfMenu): встраивается в Popup
/// кнопки 🔌 в тулбаре чата (см. ChatView: QcpButton). Список модулей + тумблеры
/// connect/disconnect + ambient state + «переподключить всё».
/// </summary>
public partial class QcpMenu : UserControl
{
    public QcpMenu()
    {
        InitializeComponent();
    }
}
