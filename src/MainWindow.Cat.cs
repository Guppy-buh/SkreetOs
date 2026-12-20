using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SkreetOs
{
    // Settings → Appearance → Cat, and the pixel cat's place in the window (Cat\CatLayer.cs).
    public partial class MainWindow
    {
        static readonly (string Name, CatSettings Coat)[] CatCoats =
        {
            ("Ginger", new CatSettings()),
            ("Tuxedo", new CatSettings { Pattern = "tuxedo", Base = "#2B2B33", Markings = "#F4F1EC", Eyes = "#F5D04C", Nose = "#E8909A" }),
            ("Calico", new CatSettings { Pattern = "calico", Base = "#FAF3E7", Markings = "#E8944A", Eyes = "#7BC47F", Nose = "#F29CA3" }),
            ("Siamese", new CatSettings { Pattern = "points", Base = "#EFE0C8", Markings = "#6B4A3A", Eyes = "#5AB4F0", Nose = "#C98A86" }),
            ("Gray", new CatSettings { Pattern = "tabby", Base = "#9AA3AE", Markings = "#646D79", Eyes = "#F0C24B", Nose = "#E59AA0" }),
            ("Black", new CatSettings { Pattern = "solid", Base = "#26262C", Markings = "#26262C", Eyes = "#B8E04A", Nose = "#8A6670" }),
            ("Socks", new CatSettings { Pattern = "socks", Base = "#8C6A4F", Markings = "#FBF6EC", Eyes = "#7BD88F", Nose = "#F29CA3" }),
        };

        bool catSyncing;

        void InitCat()
        {
            CatPet.Use(PageRoot, BottomBar);
            Tabs.SelectionChanged += (s, e) => { if (e.OriginalSource == Tabs) CatPet.SceneChanged(); };
            foreach (var (name, coat) in CatCoats)
            {
                var b = new Button
                {
                    Style = (Style)FindResource("Quiet"), Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 4, 0), ToolTip = name,
                    Content = new StackPanel
                    {
                        Children = { CatPicture(coat, 2), new TextBlock { Text = name, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) } }
                    }
                };
                AutomationPropertiesName(b, name + " cat");
                b.Click += (_, _) => ChangeCat(c => { c.Pattern = coat.Pattern; c.Base = coat.Base; c.Markings = coat.Markings; c.Eyes = coat.Eyes; c.Nose = coat.Nose; });
                CatCoatButtons.Children.Add(b);
            }
            SyncCat();
            // --snapshot compares pages, so nothing wanders through them.
            if (!App.Snapshot) CatPet.Apply(App.Config.Cat);
        }

        // Every change goes through here: applied at once, then saved with the other settings.
        internal void ChangeCat(Action<CatSettings> change)
        {
            if (catSyncing) return;
            var next = App.Config.Cat.Clone();
            change(next);
            App.Config.Cat = next.Normalized();
            CatPet.Apply(App.Config.Cat);
            SyncCat();
            App.Config.Save();
        }

        void SyncCat()
        {
            var c = App.Config.Cat;
            catSyncing = true;
            try
            {
                CatOn.IsChecked = c.Enabled;
                CatOptions.IsEnabled = c.Enabled;
                CatOptions.Opacity = c.Enabled ? 1 : 0.5;
                foreach (RadioButton b in CatActivity.Children) b.IsChecked = (string)b.Tag == c.Activity;
                foreach (RadioButton b in CatPattern.Children) b.IsChecked = (string)b.Tag == c.Pattern;
                foreach (var (box, chip, hex) in new[] { (CatBaseHex, CatBaseChip, c.Base), (CatMarkingsHex, CatMarkingsChip, c.Markings), (CatEyesHex, CatEyesChip, c.Eyes), (CatNoseHex, CatNoseChip, c.Nose) })
                {
                    box.Text = hex;
                    chip.Background = BrushFrom(hex);
                }
                CatError.Visibility = Visibility.Collapsed;
                CatPreview.Child = CatPicture(c, 4);
            }
            finally { catSyncing = false; }
        }

        // A sitting cat in these colors, each of its pixels size DIPs wide.
        static Image CatPicture(CatSettings coat, int size)
        {
            var px = new uint[CatSprite.Width * CatSprite.Height];
            CatSprite.Paint(px, new CatFrame(CatPose.Sit, 0, CatEyes.Open, 0, 1, 1), new CatCoat(coat));
            var source = BitmapSource.Create(CatSprite.Width, CatSprite.Height, 96, 96, PixelFormats.Bgra32, null, px, CatSprite.Width * 4);
            source.Freeze();
            var image = new Image { Source = source, Width = CatSprite.Width * size, Height = CatSprite.Height * size, Stretch = Stretch.Fill, SnapsToDevicePixels = true };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
            return image;
        }

        void CatOn_Click(object sender, RoutedEventArgs e) => ChangeCat(c => c.Enabled = CatOn.IsChecked == true);

        void CatActivity_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string level }) ChangeCat(c => c.Activity = level);
        }

        void CatPattern_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string pattern }) ChangeCat(c => c.Pattern = pattern);
        }

        // Colors apply on Enter or on leaving the box, like the other colors on this page. The box's Tag names the setting.
        void CatHex_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            CommitCatHex((TextBox)sender);
            e.Handled = true;
        }

        void CatHex_LostFocus(object sender, RoutedEventArgs e) => CommitCatHex((TextBox)sender);

        internal void CommitCatHex(TextBox box)
        {
            if (catSyncing) return;
            var hex = ParseHex(box.Text);
            if (hex == null) { CatError.Visibility = Visibility.Visible; return; }
            CatError.Visibility = Visibility.Collapsed;
            var part = typeof(CatSettings).GetProperty((string)box.Tag);
            if ((string)part.GetValue(App.Config.Cat) == hex) { box.Text = hex; return; }
            ChangeCat(c => part.SetValue(c, hex));
        }
    }
}
