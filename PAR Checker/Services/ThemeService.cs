#nullable disable
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ParChecker
{
    public static class ThemeService
    {
        private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaCloak = 13;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaCaptionColor = 35;
        private const int DwmwaTextColor = 36;

        public static void Apply(bool dark)
        {
            SetBrush("InkBrush", dark ? "#EDF0F3" : "#1F2937");
            SetBrush("MutedBrush", dark ? "#A7AFB9" : "#6B7280");
            SetBrush("SurfaceBrush", dark ? "#191C20" : "#F8FAFC");
            SetBrush("PanelBrush", dark ? "#22262C" : "#FFFFFF");
            SetBrush("RaisedBrush", dark ? "#2A2F36" : "#EEF2F7");
            SetBrush("TextControlBrush", dark ? "#1B1F24" : "#FFFFFF");
            SetBrush("LineBrush", dark ? "#383E46" : "#D9E1EC");
            SetBrush("QuietButtonBrush", dark ? "#2A2F36" : "#EEF2F7");
            SetBrush("QuietButtonHoverBrush", dark ? "#323840" : "#E2E8F0");
            SetBrush("QuietButtonBorderBrush", dark ? "#383E46" : "#D6DEE9");
            SetBrush("QuietButtonHoverBorderBrush", dark ? "#4A515B" : "#C8D3E1");
            SetBrush("RowHoverBrush", dark ? "#303A46" : "#EAF2FF");
            SetBrush("RowHoverBorderBrush", dark ? "#4D6F9D" : "#BFD7FF");
            SetBrush("RowArmedBrush", dark ? "#191C20" : "#CDD5DF");
            SetBrush("RowSelectedBrush", dark ? "#29384A" : "#E2EAF4");
            SetBrush("RowSelectedDropBrush", dark ? "#36577C" : "#BBD4F5");
            SetBrush("DangerTextBrush", dark ? "#F08B94" : "#B91C1C");
            SetBrush("SuccessBrush", dark ? "#7FB59D" : "#3F7A64");
        }

        public static void ApplyTitleBar(Window window, bool dark)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            HwndSource source = HwndSource.FromHwnd(handle);
            if (source != null && source.CompositionTarget != null)
            {
                source.CompositionTarget.BackgroundColor = window.AllowsTransparency
                    ? Colors.Transparent
                    : (Color)ColorConverter.ConvertFromString(dark ? "#191C20" : "#F8FAFC");
            }
            int enabled = dark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0) DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
            int caption = ColorRef((Color)ColorConverter.ConvertFromString(dark ? "#191C20" : "#FFFFFF"));
            int text = ColorRef((Color)ColorConverter.ConvertFromString(dark ? "#EDF0F3" : "#000000"));
            int border = ColorRef((Color)ColorConverter.ConvertFromString(dark ? "#383E46" : "#D9E1EC"));
            DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref caption, sizeof(int));
            DwmSetWindowAttribute(handle, DwmwaTextColor, ref text, sizeof(int));
            DwmSetWindowAttribute(handle, DwmwaBorderColor, ref border, sizeof(int));
            RefreshTitleBar(handle);
        }

        public static void PrepareForShow(Window window, bool dark)
        {
            IntPtr handle = new WindowInteropHelper(window).EnsureHandle();
            ApplyTitleBar(window, dark);
            int cloaked = 1;
            DwmSetWindowAttribute(handle, DwmwaCloak, ref cloaked, sizeof(int));
            EventHandler revealHandler = null;
            revealHandler = delegate
            {
                window.ContentRendered -= revealHandler;
                DwmFlush();
                int cloakedValue = 0;
                DwmSetWindowAttribute(handle, DwmwaCloak, ref cloakedValue, sizeof(int));
            };
            window.ContentRendered += revealHandler;
        }

        private static void SetBrush(string key, string value)
        {
            Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        }

        private static int ColorRef(Color color) { return color.R | color.G << 8 | color.B << 16; }

        private static void RefreshTitleBar(IntPtr handle)
        {
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x0037);
            if (GetForegroundWindow() == handle)
            {
                SendMessage(handle, 0x0086, IntPtr.Zero, IntPtr.Zero);
                SendMessage(handle, 0x0086, new IntPtr(1), IntPtr.Zero);
            }
            RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero, 0x0501);
            DwmFlush();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attributeValue, int attributeSize);

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hwnd, IntPtr updateRectangle, IntPtr updateRegion, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    }
}

