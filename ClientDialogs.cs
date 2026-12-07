using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace WindControl;

internal static class ClientDialogs
{
    internal static Form Window(string title, int width, int height) => new Form
    {
        Text = "WindControl · " + title, StartPosition = FormStartPosition.CenterParent,
        ClientSize = new Size(width, height), FormBorderStyle = FormBorderStyle.FixedDialog,
        MaximizeBox = false, MinimizeBox = false, BackColor = Color.FromArgb(21, 25, 33),
        ForeColor = Color.WhiteSmoke, Font = new Font("Segoe UI", 10)
    };

    internal static string TextEntry(IWin32Window owner, string title, string initial = "", bool masked = false)
    {
        using (var dialog = Window(title, 406, 108))
        {
            var input = new TextBox { Text = initial, Location = new Point(15, 15), Width = 375,
                UseSystemPasswordChar = masked, MaxLength = masked ? 256 : 64 };
            var ok = Button("Сохранить", 15, 57, DialogResult.OK);
            dialog.Controls.Add(input);
            dialog.Controls.Add(ok);
            dialog.AcceptButton = ok;
            input.SelectAll();
            return dialog.ShowDialog(owner) == DialogResult.OK ? input.Text : null;
        }
    }

    internal static string Choose(IWin32Window owner, string title, string[] choices)
    {
        if (choices.Length == 0) { MessageBox.Show(owner, "Список пуст.", "WindControl"); return null; }
        using (var dialog = Window(title, 420, 325))
        {
            var list = new ListBox { Location = new Point(15, 14), Size = new Size(390, 249), IntegralHeight = false };
            list.Items.AddRange(choices);
            list.SelectedIndex = 0;
            var ok = Button("Выбрать", 15, 277, DialogResult.OK);
            list.DoubleClick += (_, __) => { if (list.SelectedIndex >= 0) dialog.DialogResult = DialogResult.OK; };
            dialog.Controls.Add(list);
            dialog.Controls.Add(ok);
            dialog.AcceptButton = ok;
            return dialog.ShowDialog(owner) == DialogResult.OK ? list.SelectedIndex.ToString() : null;
        }
    }

    internal static (string Text, string Password)? Secret(IWin32Window owner, string device)
    {
        using (var dialog = Window("Секрет для " + device, 465, 280))
        {
            var message = new TextBox { Location = new Point(15, 14), Width = 435, Height = 139, Multiline = true,
                ScrollBars = ScrollBars.Vertical, MaxLength = 6000 };
            var advice = new Label { Location = new Point(15, 161), Size = new Size(435, 29),
                Text = "Пароль сообщите получателю отдельно." };
            var password = new TextBox { Location = new Point(15, 192), Width = 435, UseSystemPasswordChar = true, MaxLength = 256 };
            var submit = Button("Отправить", 15, 232, DialogResult.OK);
            dialog.Controls.AddRange(new Control[] { message, advice, password, submit });
            return dialog.ShowDialog(owner) == DialogResult.OK ? (message.Text, password.Text) : ((string, string)?)null;
        }
    }

    internal static Button Button(string label, int x, int y, DialogResult result = DialogResult.None) =>
        new Button { Text = label, Location = new Point(x, y), Size = new Size(146, 34), FlatStyle = FlatStyle.Flat,
            ForeColor = Color.WhiteSmoke, DialogResult = result };
}

internal static class SecretEnvelope
{
    internal static string Seal(string message, string password)
    {
        if (string.IsNullOrWhiteSpace(message) || password.Length < 12)
            throw new InvalidDataException("Для секрета введите текст и пароль длиной от 12 символов.");
        byte[] source = Encoding.UTF8.GetBytes(message);
        if (source.Length > 10_000) throw new InvalidDataException("Секрет должен занимать не больше 10 КБ.");
        using (var aes = Aes.Create())
        using (var random = RandomNumberGenerator.Create())
        {
            var salt = new byte[16];
            random.GetBytes(salt);
            aes.GenerateIV();
            using (var derived = Derive(password, salt))
            {
                aes.Key = derived.GetBytes(32);
                using (var cipher = aes.CreateEncryptor())
                using (var auth = new HMACSHA256(derived.GetBytes(32)))
                {
                    var sealedBytes = new byte[] { 1 }.Concat(salt).Concat(aes.IV).Concat(cipher.TransformFinalBlock(source, 0, source.Length)).ToArray();
                    return Convert.ToBase64String(sealedBytes.Concat(auth.ComputeHash(sealedBytes)).ToArray());
                }
            }
        }
    }

    internal static string Unseal(string message, string password)
    {
        byte[] payload = Convert.FromBase64String(message);
        if (payload.Length < 81 || payload.Length > 10_100 || payload[0] != 1) throw new InvalidDataException("Формат секрета повреждён.");
        int signed = payload.Length - 32;
        using (var derived = Derive(password, payload.Skip(1).Take(16).ToArray()))
        using (var aes = Aes.Create())
        {
            aes.Key = derived.GetBytes(32);
            using (var auth = new HMACSHA256(derived.GetBytes(32)))
            {
                byte[] expected = auth.ComputeHash(payload, 0, signed);
                int mismatch = 0;
                for (int i = 0; i < expected.Length; i++) mismatch |= expected[i] ^ payload[signed + i];
                if (mismatch != 0) throw new InvalidDataException("Неверный пароль или сообщение повреждено.");
            }
            aes.IV = payload.Skip(17).Take(16).ToArray();
            using (var decrypt = aes.CreateDecryptor())
                return Encoding.UTF8.GetString(decrypt.TransformFinalBlock(payload, 33, signed - 33));
        }
    }

    private static Rfc2898DeriveBytes Derive(string password, byte[] salt) =>
        new Rfc2898DeriveBytes(password, salt, 310_000, HashAlgorithmName.SHA256);
}
