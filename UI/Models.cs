using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using UsbClone.Core;

namespace UsbClone.UI
{
    public class NotifyBase : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void On([CallerMemberName] string name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class DiskRow : NotifyBase
    {
        public DiskInfo Info { get; }
        public DiskRow(DiskInfo info) { Info = info; }

        private bool _selected;
        public bool IsSelected { get => _selected; set { _selected = value; On(); } }

        public string Number => "磁盘 " + Info.Number;
        public string Model => Info.Model.Length > 0 ? Info.Model : "未知设备";
        public string SizeText => Analyzer.FormatSize(Info.Size);
        public string BusText => Info.BusName + (Info.IsUsb ? "" : " · 内置");
        public string StyleText => Info.Map.Style == DiskStyle.Gpt ? "GPT" : Info.Map.Style == DiskStyle.Mbr ? "MBR" : "RAW";
        public string Summary => Info.Summary;
        public bool CanWrite => !Info.IsSystemDisk;
        public string BadgeText
        {
            get
            {
                if (Info.IsSystemDisk) return "系统盘";
                if (Info.HiddenCount > 0) return Info.HiddenCount + " 隐藏区";
                return "";
            }
        }
        public string Warning => Info.IsSystemDisk ? "系统盘，禁止作为写入目标" : "";

        public void RefreshView()
        {
            On(nameof(Model)); On(nameof(SizeText)); On(nameof(BusText)); On(nameof(StyleText));
            On(nameof(Summary)); On(nameof(BadgeText)); On(nameof(Warning)); On(nameof(CanWrite));
        }
    }

    public sealed class TargetRow : NotifyBase
    {
        public DiskInfo Info { get; }
        public TargetRow(DiskInfo info) { Info = info; Status = "等待"; }

        public string Number => "盘 " + Info.Number;
        public string Model => Info.Model;

        private string _status;
        public string Status { get => _status; set { _status = value; On(); } }

        private double _percent;
        public double Percent { get => _percent; set { _percent = value; On(); } }

        private string _speed = "-";
        public string Speed { get => _speed; set { _speed = value; On(); } }

        private string _detail = "";
        public string Detail { get => _detail; set { _detail = value; On(); } }
    }
}
