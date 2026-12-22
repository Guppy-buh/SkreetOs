using System.Windows;

namespace SkreetOs
{
    // Other computers' tasks and chats (docs/SYNC.md 11 and 19): the page, and their groups under the task rail.
    public partial class MainWindow
    {
        IOtherComputers others;   // null: nothing to do with sync (--snapshot, tests)

        void InitOthers(IOtherComputers from) => others = from;

        void NavOthers_Click(object sender, RoutedEventArgs e) { CloseDrawer(); Tabs.SelectedItem = OthersTab; }
    }
}
