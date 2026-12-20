using System.Windows;

namespace SkreetOs
{
    // Asked once, on the first start with profiles. Closing it answers nothing, and then SkreetOs doesn't start.
    // With data from before profiles the only profile on offer is Personal.
    public partial class ProfileWindow : Window
    {
        Profile? answer;

        public ProfileWindow(bool personalData)
        {
            InitializeComponent();
            if (personalData)
            {
                Heading.Text = "Your SkreetOs data becomes Personal";
                Details.Text = "SkreetOs now keeps Personal and Work completely apart. Everything you already have stays where it is and is marked Personal. " +
                    "A backup is made and checked first; if that fails, nothing changes.\n\n" +
                    "If this is a Work computer, click Quit: the data already here has to be moved away first.";
                WorkBtn.Visibility = Visibility.Collapsed;
                PersonalBtn.Content = "Back up and continue";
            }
            else
            {
                Heading.Text = "Is this SkreetOs Personal or Work?";
                Details.Text = "It stays that way. Personal and Work never share accounts, agents, chats, tasks, settings or history, " +
                    "and a computer account only ever holds one of them.";
            }
        }

        public static Profile? Ask(bool personalData)
        {
            var w = new ProfileWindow(personalData);
            w.ShowDialog();
            return w.answer;
        }

        void Personal_Click(object sender, RoutedEventArgs e) { answer = Profile.Personal; Close(); }
        void Work_Click(object sender, RoutedEventArgs e) { answer = Profile.Work; Close(); }
    }
}
