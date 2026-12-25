using System.Windows.Controls;
using System.Windows.Media;

namespace Sidekick;

public partial class Badge : UserControl
{
    public Badge() => InitializeComponent();
    public void Update(string title, string subtitle, Brush accent)
    {
        TitleText.Text = title;
        Hint.Text = subtitle;
        Dot.Fill = accent;
    }
}
