using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace PadHop
{
    internal enum Side { Right, Left, Top, Bottom }
    /// <summary>Absolute: 커서 자리를 콕 집어 보낸다. Relative: 움직인 만큼만 보낸다. Basic: 가장 단순한 구성(다시 연결해야 바뀐다).</summary>
    internal enum Pointer { Absolute, Relative, Basic }
    internal enum LangKey { CtrlSpace, CapsLock, Globe }

    /// <summary>%LOCALAPPDATA%\PadHop\settings.ini. 한 줄에 "이름=값" 하나. 모르는 줄은 무시한다.</summary>
    internal sealed class Settings
    {
        public static readonly string[] ModelNames =
        {
            "iPad Pro 13 (M4 이후)", "iPad Pro 12.9 · Air 13", "iPad Pro 11 (M4 이후)", "iPad Pro 11 (2018~2022)",
            "iPad Air 11 · Air(4·5세대) · iPad(10세대~)", "iPad(7~9세대) 10.2", "iPad Air 3 · Pro 10.5", "iPad mini (6세대~)", "iPad 9.7 · mini(5세대까지)"
        };
        /// <summary>눕혔을 때 화면 크기(포인트)와 1인치당 포인트.</summary>
        private static readonly int[,] ModelSizes =
        {
            { 1376, 1032, 132 }, { 1366, 1024, 132 }, { 1210, 834, 132 }, { 1194, 834, 132 },
            { 1180, 820, 132 }, { 1080, 810, 132 }, { 1112, 834, 132 }, { 1133, 744, 163 }, { 1024, 768, 132 }
        };

        public bool SetupDone = false;
        public Side Side = Side.Right;
        public int Model = 4;
        public bool Portrait = false;
        public Pointer Pointer = Pointer.Absolute;
        public double Speed = 1.0;
        /// <summary>화면 끝에서 이만큼(px) 더 밀면 넘어간다.</summary>
        public int Push = 60;
        public bool EdgeEnabled = true;
        public bool CtrlIsCmd = true;
        public bool WindowsScroll = true;
        public int ScrollStep = 1;
        public LangKey LangKey = LangKey.CtrlSpace;
        public string HostId = "";

        public Size Screen
        {
            get
            {
                int m = Math.Max(0, Math.Min(ModelNames.Length - 1, Model));
                return Portrait ? new Size(ModelSizes[m, 1], ModelSizes[m, 0]) : new Size(ModelSizes[m, 0], ModelSizes[m, 1]);
            }
        }

        public int PointsPerInch => ModelSizes[Math.Max(0, Math.Min(ModelNames.Length - 1, Model)), 2];

        private static readonly string FilePath = Path.Combine(Log.Dir, "settings.ini");

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (File.Exists(FilePath))
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        int i = line.IndexOf('=');
                        var field = i < 1 ? null : typeof(Settings).GetField(line.Substring(0, i).Trim(), BindingFlags.Public | BindingFlags.Instance);
                        if (field == null) continue;
                        string value = line.Substring(i + 1).Trim();
                        try
                        {
                            field.SetValue(s, field.FieldType.IsEnum
                                ? Enum.Parse(field.FieldType, value)
                                : Convert.ChangeType(value, field.FieldType, CultureInfo.InvariantCulture));
                        }
                        catch { }
                    }
            }
            catch (Exception ex) { Log.Write("[설정] 읽기 실패 " + ex.Message); }
            s.Speed = Math.Max(0.2, Math.Min(5, s.Speed));
            s.Push = Math.Max(1, Math.Min(1000, s.Push));
            s.ScrollStep = Math.Max(1, Math.Min(10, s.ScrollStep));
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Log.Dir);
                var sb = new StringBuilder();
                foreach (var f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                    sb.Append(f.Name).Append('=').AppendLine(Convert.ToString(f.GetValue(this), CultureInfo.InvariantCulture));
                File.WriteAllText(FilePath + ".new", sb.ToString(), Encoding.UTF8);
                if (File.Exists(FilePath)) File.Replace(FilePath + ".new", FilePath, null); else File.Move(FilePath + ".new", FilePath);
            }
            catch (Exception ex) { Log.Write("[설정] 저장 실패 " + ex.Message); }
        }
    }
}
