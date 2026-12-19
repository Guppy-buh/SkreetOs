using System.Windows;
using System.Windows.Controls;

namespace SkreetOs
{
    // Settings → Connections → Voice: reading new chat pane messages aloud (VoiceReader.cs).
    public partial class MainWindow
    {
        bool fillingVoice;

        void InitVoiceSettings()
        {
            var v = App.Config.Voice;
            fillingVoice = true;
            VoiceCheck.IsChecked = v.Enabled;
            VoiceNameCheck.IsChecked = v.SayPaneName;
            VoiceRateSlider.Value = v.Rate;
            VoiceVolumeSlider.Value = v.Volume;
            VoiceBox.ItemsSource = NeuralVoices.All;
            VoiceBox.SelectedItem = NeuralVoices.Find(v.Voice);
            if (!NeuralVoices.Installed) VoiceStatus.Text = "The voices aren't downloaded yet: run build.ps1 while online, then restart.";
            fillingVoice = false;
        }

        void SetVoiceEnabled(bool on)
        {
            App.Config.Voice.Enabled = on;
            VoiceCheck.IsChecked = on;
            if (!on) VoiceReader.StopAll();
            foreach (var p in panes) p.UpdateVoiceButton();
            App.Config.Save();
        }

        void Voice_Click(object sender, RoutedEventArgs e) => SetVoiceEnabled(VoiceCheck.IsChecked == true);

        void VoiceName_Click(object sender, RoutedEventArgs e)
        {
            App.Config.Voice.SayPaneName = VoiceNameCheck.IsChecked == true;
            App.Config.Save();
        }

        void VoiceBox_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (fillingVoice || VoiceBox.SelectedItem is not NeuralVoice voice) return;
            App.Config.Voice.Voice = voice.Id;
            App.Config.Save();
        }

        void VoiceSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (fillingVoice || !IsInitialized) return;
            App.Config.Voice.Rate = (int)VoiceRateSlider.Value;
            App.Config.Voice.Volume = (int)VoiceVolumeSlider.Value;
            App.Config.Save();
        }

        async void VoiceTest_Click(object sender, RoutedEventArgs e)
        {
            VoiceStatus.Text = "";
            if (await VoiceReader.Test() is string problem) VoiceStatus.Text = "Couldn't speak: " + problem;
        }

        void VoiceStop_Click(object sender, RoutedEventArgs e) => VoiceReader.StopAll();
    }
}
