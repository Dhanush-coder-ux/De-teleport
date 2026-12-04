using CommunityToolkit.Mvvm.ComponentModel;

namespace RemoteX.Desktop.ViewModels;

public enum NavigationSection
{
    Home = 0,
    RecentSessions = 1,
    MyDevices = 2,
    Settings = 3,
    About = 4,
    Connect = 5,
    SessionViewer = 6
}

public abstract class ViewModelBase : ObservableObject
{
}
