using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PcStayAwake
{
    /// <summary>Tray-Icon, Menü und die eigentliche Wach-Logik.</summary>
    internal sealed class TrayApp : ApplicationContext
    {
        const int KeepAliveIntervalMs = 50000;

        readonly Settings settings;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly Font toggleFont;
        readonly Control invoker;
        readonly System.Windows.Forms.Timer keepAliveTimer;
        readonly System.Windows.Forms.Timer countdownTimer;
        readonly EventWaitHandle showEvent;
        readonly EventWaitHandle exitEvent;
        readonly Thread listener;
        readonly Icon iconActive, iconSystemOnly, iconPaused;

        readonly ToolStripMenuItem statusItem, toggleItem, durationMenu, modeDisplayItem, modeSystemItem;

        SettingsForm settingsForm;
        bool active;
        long? endTimestamp;
        volatile bool exiting;
        bool disposed;

        public TrayApp(bool launchedByAutostart)
        {
            settings = Settings.Load();

            invoker = new Control();
            IntPtr forceHandle = invoker.Handle; // Handle erzeugen, damit BeginInvoke funktioniert

            Size iconSize = SystemInformation.SmallIconSize;
            iconActive = new Icon(IconArt.CreateIcon(IconVariant.Active), iconSize);
            iconSystemOnly = new Icon(IconArt.CreateIcon(IconVariant.SystemOnly), iconSize);
            iconPaused = new Icon(IconArt.CreateIcon(IconVariant.Paused), iconSize);

            // ---- Menü ----
            menu = new ContextMenuStrip();
            statusItem = new ToolStripMenuItem("Status") { Enabled = false };
            toggleItem = new ToolStripMenuItem("Pausieren", null, delegate { Toggle(); });
            toggleFont = new Font(toggleItem.Font, FontStyle.Bold);
            toggleItem.Font = toggleFont;

            durationMenu = new ToolStripMenuItem("Aktiv für");
            foreach (int minutes in Settings.Durations)
            {
                int m = minutes;
                var item = new ToolStripMenuItem(Settings.DurationLabel(m), null, delegate { SetActive(true, m); });
                item.Tag = m;
                durationMenu.DropDownItems.Add(item);
            }

            var modeMenu = new ToolStripMenuItem("Modus");
            modeDisplayItem = new ToolStripMenuItem("Bildschirm an + PC wach", null, delegate { SetMode(AwakeMode.DisplayAndSystem); });
            modeSystemItem = new ToolStripMenuItem("Nur PC wach (Bildschirm darf aus)", null, delegate { SetMode(AwakeMode.SystemOnly); });
            modeMenu.DropDownItems.Add(modeDisplayItem);
            modeMenu.DropDownItems.Add(modeSystemItem);

            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(toggleItem);
            menu.Items.Add(durationMenu);
            menu.Items.Add(modeMenu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Einstellungen…", null, delegate { ShowSettings(); }));
            menu.Items.Add(new ToolStripMenuItem("Beenden", null, delegate { ExitApp(); }));

            tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true, Icon = iconPaused };
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Toggle(); };

            // ---- Timer ----
            keepAliveTimer = new System.Windows.Forms.Timer { Interval = KeepAliveIntervalMs };
            keepAliveTimer.Tick += delegate { KeepAlive(); };

            countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            countdownTimer.Tick += delegate { OnCountdown(); };
            countdownTimer.Start();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            // ---- Signale anderer Instanzen (zweiter Start / Setup / Deinstallation) ----
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppInfo.ShowEventName);
            exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppInfo.ExitEventName);
            listener = new Thread(ListenForSignals) { IsBackground = true, Name = "SignalListener" };
            listener.Start();

            // ---- Startzustand ----
            bool startActive = settings.StartBehavior == StartBehavior.Active
                || (settings.StartBehavior == StartBehavior.RememberLast && settings.LastActive);
            SetActive(startActive, settings.DefaultDurationMinutes);

            if (!launchedByAutostart)
                Notify(startActive ? "pcStayAwake läuft" : "pcStayAwake ist pausiert",
                    "Linksklick aufs Tray-Icon schaltet an/aus, Rechtsklick öffnet das Menü.");
        }

        // ================= Logik =================

        void Toggle()
        {
            SetActive(!active, settings.DefaultDurationMinutes);
        }

        void SetActive(bool on, int minutes, bool persistLastActive = true)
        {
            active = on;
            if (on && minutes > 0)
            {
                long durationTicks = (long)Math.Round(minutes * 60.0 * Stopwatch.Frequency);
                endTimestamp = Stopwatch.GetTimestamp() + durationTicks;
            }
            else
            {
                endTimestamp = null;
            }

            Power.Apply(active, settings.Mode);
            if (active)
            {
                KeepAlive();
                keepAliveTimer.Start();
            }
            else
            {
                keepAliveTimer.Stop();
            }

            if (persistLastActive && settings.LastActive != active)
            {
                settings.LastActive = active;
                settings.Save();
            }

            foreach (ToolStripItem item in durationMenu.DropDownItems)
            {
                var mi = item as ToolStripMenuItem;
                if (mi != null) mi.Checked = active && (int)mi.Tag == (endTimestamp.HasValue ? minutes : 0);
            }
            UpdateUi();
        }

        bool TryGetRemaining(out TimeSpan remaining)
        {
            if (!endTimestamp.HasValue)
            {
                remaining = TimeSpan.Zero;
                return false;
            }
            long diff = endTimestamp.Value - Stopwatch.GetTimestamp();
            if (diff <= 0)
            {
                remaining = TimeSpan.Zero;
                return true;
            }
            long timeSpanTicks = (long)((double)diff * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
            remaining = TimeSpan.FromTicks(timeSpanTicks);
            return true;
        }

        void SetMode(AwakeMode mode)
        {
            settings.Mode = mode;
            settings.Save();
            Power.Apply(active, settings.Mode);
            UpdateUi();
        }

        void KeepAlive()
        {
            if (!active) return;
            // Zustand regelmäßig erneut setzen – robust gegen Treiber/Tools, die ihn zurücksetzen.
            Power.Apply(true, settings.Mode);
            if (settings.Mode == AwakeMode.DisplayAndSystem && settings.SimulateInput)
                Power.SimulateActivity();
        }

        void OnCountdown()
        {
            if (!active || !endTimestamp.HasValue) return;
            TimeSpan remaining;
            if (TryGetRemaining(out remaining) && remaining <= TimeSpan.Zero)
            {
                SetActive(false, 0, false);
                Notify("pcStayAwake pausiert", "Die eingestellte Zeit ist abgelaufen.");
                return;
            }
            UpdateUi();
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && !exiting)
            {
                BeginInvokeSafe(delegate
                {
                    if (exiting || !active) return;
                    TimeSpan remaining;
                    if (TryGetRemaining(out remaining) && remaining <= TimeSpan.Zero)
                    {
                        OnCountdown();
                        return;
                    }
                    KeepAlive();
                });
            }
        }

        void ApplySettings(Settings updated)
        {
            int previousDuration = settings.DefaultDurationMinutes;
            settings.Mode = updated.Mode;
            settings.SimulateInput = updated.SimulateInput;
            settings.StartBehavior = updated.StartBehavior;
            settings.DefaultDurationMinutes = updated.DefaultDurationMinutes;
            settings.ShowNotifications = updated.ShowNotifications;
            settings.Save();

            if (active && settings.DefaultDurationMinutes != previousDuration)
            {
                SetActive(true, settings.DefaultDurationMinutes);
                return;
            }

            Power.Apply(active, settings.Mode);
            if (active) KeepAlive();
            UpdateUi();
        }

        // ================= UI =================

        void UpdateUi()
        {
            string status;
            if (!active) status = "Pausiert";
            else
            {
                string what = settings.Mode == AwakeMode.DisplayAndSystem ? "Bildschirm + PC" : "Nur PC";
                TimeSpan left;
                if (TryGetRemaining(out left))
                {
                    if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                    status = string.Format("Aktiv ({0}) – noch {1}:{2:00}:{3:00}",
                        what, (int)left.TotalHours, left.Minutes, left.Seconds);
                }
                else status = "Aktiv (" + what + ") – unbegrenzt";
            }

            statusItem.Text = status;
            toggleItem.Text = active ? "Pausieren" : "Aktivieren";
            modeDisplayItem.Checked = settings.Mode == AwakeMode.DisplayAndSystem;
            modeSystemItem.Checked = settings.Mode == AwakeMode.SystemOnly;

            tray.Icon = !active ? iconPaused
                : settings.Mode == AwakeMode.DisplayAndSystem ? iconActive : iconSystemOnly;
            string tip = AppInfo.Name + ": " + status;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        void Notify(string title, string text)
        {
            if (settings.ShowNotifications)
                tray.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);
        }

        void ShowSettings()
        {
            if (settingsForm != null && !settingsForm.IsDisposed)
            {
                if (settingsForm.WindowState == FormWindowState.Minimized)
                    settingsForm.WindowState = FormWindowState.Normal;
                settingsForm.Activate();
                return;
            }
            settingsForm = new SettingsForm(settings.Clone());
            settingsForm.SettingsApplied += ApplySettings;
            settingsForm.FormClosed += delegate { settingsForm = null; };
            settingsForm.Show();
            settingsForm.Activate();
        }

        // ================= Lebenszyklus =================

        void BeginInvokeSafe(MethodInvoker action)
        {
            if (exiting || disposed || invoker == null || invoker.IsDisposed || !invoker.IsHandleCreated)
                return;
            try
            {
                invoker.BeginInvoke(action);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        void ListenForSignals()
        {
            var handles = new WaitHandle[] { showEvent, exitEvent };
            try
            {
                while (!exiting)
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (exiting) return;
                    if (idx == 0)
                    {
                        BeginInvokeSafe(ShowSettings);
                    }
                    else
                    {
                        BeginInvokeSafe(ExitApp);
                        return;
                    }
                }
            }
            catch (ObjectDisposedException) { }
        }

        void ExitApp()
        {
            if (exiting) return;
            exiting = true;

            try { exitEvent.Set(); } catch { }
            if (listener != null && listener.IsAlive && Thread.CurrentThread != listener)
                listener.Join(200);

            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Close();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            keepAliveTimer.Stop();
            countdownTimer.Stop();
            Power.Apply(false, settings.Mode);

            Dispose();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                exiting = true;
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                keepAliveTimer.Dispose();
                countdownTimer.Dispose();
                tray.Visible = false;
                tray.Icon = null;
                tray.Dispose();
                menu.Dispose();
                toggleFont.Dispose();
                iconActive.Dispose();
                iconSystemOnly.Dispose();
                iconPaused.Dispose();
                showEvent.Dispose();
                exitEvent.Dispose();
                invoker.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
