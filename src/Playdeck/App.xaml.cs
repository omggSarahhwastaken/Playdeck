using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Playdeck
{
    public partial class App : Application
    {
        private Mutex _mutex;
        private EventWaitHandle _showEvent;

        protected override void OnStartup(StartupEventArgs e)
        {
            _mutex = new Mutex(true, "PlaydeckSingleInstance", out bool first);
            _showEvent = new EventWaitHandle(false,
                EventResetMode.AutoReset, "PlaydeckShowWindow");
            if (!first)
            {
                _showEvent.Set();
                Shutdown();
                return;
            }
            Task.Run(() =>
            {
                while (_showEvent.WaitOne())
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (MainWindow is MainWindow window)
                            window.RestoreFromTray();
                    });
                }
            });
            base.OnStartup(e);
        }
    }
}
