using System.Drawing;
using Bridge.Core.Identity;
using Bridge.Core.Pairing;
using Bridge.Core.Qr;
using Bridge.Net;

namespace Bridge.Windows;

/// <summary>Shows the pairing QR code with a countdown. Closes itself when a device pairs.</summary>
internal sealed class PairingForm : Form
{
    private readonly BridgeServer _server;
    private readonly PictureBox _qr = new() { SizeMode = PictureBoxSizeMode.Zoom, Dock = DockStyle.Fill, BackColor = Color.White };
    private readonly Label _countdown = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private DateTimeOffset _expires;
    private string _link = "";

    public PairingForm(BridgeServer server)
    {
        _server = server;
        Text = "Pair a device with Bridge";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(420, 560);
        Font = new Font("Segoe UI", 10f);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            ColumnCount = 1,
            RowCount = 5,
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(new Label
        {
            Text = "Scan with the Bridge app",
            AutoSize = true,
            Font = new Font("Segoe UI Semibold", 14f),
            Margin = new Padding(0, 0, 0, 6),
        });
        layout.Controls.Add(new Label
        {
            Text = "Open Bridge on your iPhone or iPad, tap Pair, and point the camera here. Both screens will then show the same 6-digit code.",
            AutoSize = true,
            MaximumSize = new Size(380, 0),
            Margin = new Padding(0, 0, 0, 12),
        });
        layout.Controls.Add(_qr);
        layout.Controls.Add(_countdown);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var refresh = new Button { Text = "New code", AutoSize = true };
        refresh.Click += (_, _) => ShowNewCode();
        var copy = new Button { Text = "Copy link", AutoSize = true };
        copy.Click += (_, _) =>
        {
            // For pairing without the Camera: paste this into Bridge on the phone ("Paste a pairing link").
            Clipboard.SetText(_link);
            copy.Text = "Copied";
        };
        buttons.Controls.Add(close);
        buttons.Controls.Add(refresh);
        buttons.Controls.Add(copy);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        CancelButton = close;

        _timer.Tick += (_, _) => UpdateCountdown();
        _server.Paired += OnPaired;
        ShowNewCode();
        _timer.Start();
    }

    private void ShowNewCode()
    {
        var payload = _server.BeginPairing();
        _expires = DateTimeOffset.FromUnixTimeMilliseconds(payload.ExpiresAtMs);
        _link = PairingLink.Create(payload);
        var old = _qr.Image;
        _qr.Image = Render(QrCode.EncodeText(_link, QrEcc.Medium));
        old?.Dispose();
        UpdateCountdown();
        AppLog.Info($"Pairing window opened, fingerprint {Fingerprints.Pretty(payload.Fingerprint)}");
    }

    private void UpdateCountdown()
    {
        var left = _expires - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            _countdown.Text = "This code expired. Click New code.";
            _qr.Enabled = false;
            _qr.Image?.Dispose();
            _qr.Image = null;
            return;
        }
        _qr.Enabled = true;
        _countdown.Text = $"Code expires in {left.Minutes}:{left.Seconds:D2}";
    }

    private static Bitmap Render(QrCode qr, int scale = 8, int border = 4)
    {
        int size = (qr.Size + border * 2) * scale;
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.White);
        for (int y = 0; y < qr.Size; y++)
            for (int x = 0; x < qr.Size; x++)
                if (qr[x, y])
                    g.FillRectangle(Brushes.Black, (x + border) * scale, (y + border) * scale, scale, scale);
        return bitmap;
    }

    private void OnPaired(Bridge.Core.Devices.PairedDevice device)
    {
        if (IsDisposed) return;
        BeginInvoke(() =>
        {
            if (!IsDisposed) Close();
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _server.Paired -= OnPaired;
            _timer.Dispose();
            _qr.Image?.Dispose();
        }
        base.Dispose(disposing);
    }
}
