using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using UsbClone.Core;
using UsbClone.UI;

namespace UsbClone
{
    public partial class MainWindow : Window
    {
        private readonly ObservableCollection<DiskRow> _rows = new ObservableCollection<DiskRow>();
        private readonly ObservableCollection<TargetRow> _targets = new ObservableCollection<TargetRow>();
        private CancellationTokenSource _cts;
        private bool _busy;
        private DiskAnalysis _analysis;
        private DiskRow _backupRow;

        public MainWindow()
        {
            InitializeComponent();
            DiskList.ItemsSource = _rows;
            TargetList.ItemsSource = _targets;
            Loaded += async (_, __) => await RefreshDisks();
            CheckAdmin();
            AppendLog("USBClone 启动。备份=读取源盘生成稀疏镜像；写入=把镜像并发刷进多支 U 盘，并自动刷新磁盘身份。");
        }

        // 设计尺寸（96DPI 下的像素），按系统缩放比例换算，保证 125%/150%/200% 下窗口大小合适
        private const int DesignW = 1100;
        private const int DesignH = 612;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetDpiForWindow(IntPtr hwnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        private void FitToDpi()
        {
            try
            {
                var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                int dpi = GetDpiForWindow(h);
                double s = dpi > 0 ? dpi / 96.0 : 1.0;
                Width = DesignW * s;
                Height = DesignH * s;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    RECT r;
                    if (!GetWindowRect(h, out r)) return;
                    double actual = r.Right - r.Left;
                    if (actual < DesignW * s * 1.15)
                    {
                        // WPF 未按物理像素放大窗口时，直接按物理像素设定，保证布局不被裁切
                        SetWindowPos(h, IntPtr.Zero, 0, 0, (int)(DesignW * s), (int)(DesignH * s), 0x0002 | 0x0004);
                    }
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }
            catch { }
        }

        private void WorkTab_Checked(object sender, RoutedEventArgs e)
        {
            if (PnlBackup == null) return;
            bool b = TabBackup.IsChecked == true;
            bool w = TabWrite.IsChecked == true;
            PnlBackup.Visibility = b ? Visibility.Visible : Visibility.Collapsed;
            PnlWrite.Visibility = w ? Visibility.Visible : Visibility.Collapsed;
            PnlLog.Visibility = (!b && !w) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CheckAdmin()
        {
            try
            {
                var id = WindowsIdentity.GetCurrent();
                bool admin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                AdminText.Text = admin ? "已以管理员运行" : "未提权：无法访问物理磁盘，请以管理员身份重启";
                AdminText.Foreground = admin
                    ? (System.Windows.Media.Brush)FindResource("Accent2Brush")
                    : (System.Windows.Media.Brush)FindResource("WarnBrush");
            }
            catch { }
        }

        private void AppendLog(string line)
        {
            string ts = DateTime.Now.ToString("HH:mm:ss");
            LogBox.AppendText($"[{ts}] {line}{Environment.NewLine}");
            LogBox.ScrollToEnd();
        }

        private async Task RefreshDisks(bool silent = false)
        {
            if (_busy) return;
            StatusText.Text = "正在枚举磁盘…";
            var include = ChkInternal.IsChecked == true;
            List<DiskInfo> disks;
            try
            {
                disks = await Task.Run(() => DiskEnumerator.Enumerate(include, s => Dispatcher.Invoke(() => AppendLog(s))));
            }
            catch (Exception ex)
            {
                AppendLog("枚举失败：" + ex.Message);
                StatusText.Text = "枚举失败：" + ex.Message;
                return;
            }
            var selected = new HashSet<int>(_rows.Where(r => r.IsSelected).Select(r => r.Info.Number));
            _rows.Clear();
            foreach (var d in disks.OrderBy(d => d.Number))
            {
                var row = new DiskRow(d) { IsSelected = selected.Contains(d.Number) };
                row.PropertyChanged += Row_PropertyChanged;
                _rows.Add(row);
            }
            UpdateTargets();
            StatusText.Text = $"发现 {disks.Count} 个磁盘（{(include ? "含内置" : "仅 USB/移动")}）";
            if (!silent) AppendLog($"枚举完成：{disks.Count} 个磁盘");
        }

        private void Row_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DiskRow.IsSelected)) UpdateTargets();
        }

        private void UpdateTargets()
        {
            var selected = _rows.Where(r => r.IsSelected && r.CanWrite).Select(r => r.Info).ToList();
            var live = _targets.Select(t => t.Info.Number).ToList();
            if (!live.SequenceEqual(selected.Select(d => d.Number)) && !_busy)
            {
                _targets.Clear();
                foreach (var d in selected) _targets.Add(new TargetRow(d));
            }
            int blocked = _rows.Count(r => r.IsSelected && !r.CanWrite);
            TargetCountText.Text = $"已选 {selected.Count} 个目标" + (blocked > 0 ? $"，已忽略 {blocked} 个系统盘" : "");
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await RefreshDisks();
        }

        private async void ChkInternal_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) { ChkInternal.IsChecked = !ChkInternal.IsChecked; return; }
            await RefreshDisks();
        }

        private void DiskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_busy) return;
            var row = DiskList.SelectedItem as DiskRow;
            if (row == null) return;
            _backupRow = row;
            _analysis = null;
            BackupTitle.Text = $"磁盘 {row.Info.Number} · {row.Model}";
            BackupMeta.Text = $"{row.SizeText}  {row.BusText}  {row.Info.Summary}  " + (row.Info.IsSystemDisk ? "【系统盘，仅可备份】" : "");
            AnalysisBox.Text = "";
            EstimateText.Text = "点击“开始分析”识别分区结构与隐藏区。";
        }

        private async void BtnAnalyze_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _backupRow == null) return;
            await AnalyzeAsync(_backupRow.Info);
        }

        private async Task AnalyzeAsync(DiskInfo disk)
        {
            SetBusy(true, "分析中…");
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                var analysis = await Task.Run(() =>
                {
                    using (var dev = RawDisk.Open(disk.Number, false))
                        return Analyzer.Analyze(disk, dev);
                });
                _analysis = analysis;
                AnalysisBox.Text = FormatAnalysis(disk, analysis);
                EstimateText.Text = $"完整模式读取 {Analyzer.FormatSize(analysis.FullReadBytes)}；极速模式预计 {Analyzer.FormatSize(analysis.FastReadBytes)}（跳过文件系统空闲簇，仍保留隐藏区与表外数据）。";
                AppendLog($"分析磁盘 {disk.Number} 完成，用时 {sw.Elapsed.TotalSeconds:F1}s");
                StatusText.Text = $"分析完成：{disk.Model}";
            }
            catch (Exception ex)
            {
                AppendLog("分析失败：" + ex.Message);
                StatusText.Text = "分析失败：" + ex.Message;
            }
            finally { SetBusy(false, ""); }
        }

        private static string FormatAnalysis(DiskInfo disk, DiskAnalysis an)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"磁盘 {disk.Number}  {disk.Model}  {Analyzer.FormatSize(disk.Size)}  {an.StyleText}");
            if (disk.Map.Style == DiskStyle.Mbr)
                sb.AppendLine($"MBR 磁盘签名 0x{disk.Map.DiskSignature:X8}");
            if (disk.Map.Style == DiskStyle.Gpt)
                sb.AppendLine($"GPT 磁盘 GUID {disk.Map.DiskGuid}");
            sb.AppendLine($"双启动结构：{(an.DualBoot ? "MBR + UEFI（是）" : "未识别")}");
            sb.AppendLine("分区：");
            foreach (var p in disk.Partitions.OrderBy(p => p.Start))
            {
                string flags = p.IsHidden ? " [隐藏]" : "";
                string reasons = p.HiddenReasons.Count > 0 ? "  " + string.Join("；", p.HiddenReasons) : "";
                sb.AppendLine($"  @{p.Start / 1024.0 / 1024 / 1024:F3}GB  {Analyzer.FormatSize(p.Length),-10} {p.FileSystem,-8} {(p.Letter.Length > 0 ? p.Letter : "无盘符"),-4} {p.Raw.TypeText}{flags}");
                if (reasons.Length > 0) sb.AppendLine("      ↳ " + string.Join("；", p.HiddenReasons));
            }
            sb.AppendLine("分区表之外的空间：");
            if (an.Gaps.Count == 0) sb.AppendLine("  无");
            foreach (var g in an.Gaps)
            {
                sb.AppendLine($"  @{g.Start / 1024.0 / 1024 / 1024:F3}GB  {Analyzer.FormatSize(g.Length),-10} 扫描 {Analyzer.FormatSize(g.ScannedBytes),-10} 非零 {Analyzer.FormatSize(g.NonZeroBytes),-10} 疑似引导扇区 {g.SuspiciousBootSectors}" + (g.Truncated ? "（大空隙抽样）" : ""));
                foreach (var off in g.SuspiciousOffsets.Take(4))
                    sb.AppendLine($"      ↳ 可疑引导扇区 @{off / 1024.0 / 1024 / 1024:F3}GB");
            }
            if (an.Notes.Count > 0)
            {
                sb.AppendLine("提示：");
                foreach (var n in an.Notes) sb.AppendLine("  · " + n.Replace("\n", " "));
            }
            return sb.ToString();
        }

        private void BtnBrowseBackup_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Title = "保存镜像",
                Filter = "UsbClone 镜像 (*.usbimg)|*.usbimg|所有文件 (*.*)|*.*",
                FileName = "PE-Backup.usbimg",
                DefaultExt = ".usbimg"
            };
            if (dlg.ShowDialog() == true) BackupPath.Text = dlg.FileName;
        }

        private async void BtnBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            if (_backupRow == null) { MessageBox.Show("请先在左侧选择一个要备份的磁盘。"); return; }
            string path = BackupPath.Text?.Trim();
            if (string.IsNullOrWhiteSpace(path)) { MessageBox.Show("请填写镜像保存路径。"); return; }
            if (_analysis == null) await AnalyzeAsync(_backupRow.Info);
            if (_analysis == null) return;
            bool fast = RbFast.IsChecked == true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            }
            catch (Exception ex) { MessageBox.Show("保存目录不可用：" + ex.Message); return; }

            _cts = new CancellationTokenSource();
            SetBusy(true, "备份中…");
            BtnCancelBackup.IsEnabled = true;
            BackupProgress.Value = 0;
            var disk = _backupRow.Info;
            var analysis = _analysis;
            var swp = Stopwatch.StartNew();
            try
            {
                var progress = new Progress<BackupProgress>(p =>
                {
                    BackupProgress.Value = p.Percent;
                    BackupStatus.Text = $"{p.Phase}  {p.Percent}%   已读 {Analyzer.FormatSize(p.BytesRead)} / {Analyzer.FormatSize(p.TotalToRead)}   有效块 {Analyzer.FormatSize(p.PresentBytes)}   {Analyzer.FormatSize((long)p.BytesPerSecond)}/s";
                    StatusText.Text = $"备份 {p.Percent}% · {Analyzer.FormatSize((long)p.BytesPerSecond)}/s";
                });
                await Task.Run(() =>
                {
                    using (var dev = RawDisk.Open(disk.Number, false))
                        BackupEngine.Run(dev, disk, analysis, path, fast, progress, _cts.Token);
                }, _cts.Token);

                var fi = new FileInfo(path);
                BackupStatus.Text = $"备份完成：{Analyzer.FormatSize(fi.Length)}，用时 {swp.Elapsed.TotalSeconds:F1}s";
                BackupProgress.Value = 100;
                AppendLog($"备份完成 → {path}（{Analyzer.FormatSize(fi.Length)}）用时 {swp.Elapsed.TotalSeconds:F1}s，模式 {(fast ? "极速" : "完整")}");
                StatusText.Text = "备份完成";
                ImagePath.Text = path;
                LoadImageInfo(path);
            }
            catch (OperationCanceledException)
            {
                BackupStatus.Text = "已取消（未完成的镜像已删除）";
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                AppendLog("备份已取消");
            }
            catch (Exception ex)
            {
                BackupStatus.Text = "失败：" + ex.Message;
                AppendLog("备份失败：" + ex.Message);
            }
            finally
            {
                BtnCancelBackup.IsEnabled = false;
                SetBusy(false, "");
            }
        }

        private void BtnCancelBackup_Click(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
            BackupStatus.Text = "正在取消…";
        }

        private async void BtnBrowseImage_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择镜像",
                Filter = "UsbClone 镜像 (*.usbimg)|*.usbimg|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                ImagePath.Text = dlg.FileName;
                await LoadImageInfo(dlg.FileName);
            }
        }

        private Task LoadImageInfo(string path)
        {
            return Task.Run(() =>
            {
                try
                {
                    var img = ImageReader.Open(path);
                    var meta = img.Meta;
                    string info = $"{Analyzer.FormatSize(img.FileLength)} · 源盘 {Analyzer.FormatSize(img.Header.DiskSize)} · {meta.Style} · " +
                                  $"{meta.Partitions.Count} 分区（隐藏 {meta.Partitions.Count(p => p.Hidden)}） · 有效数据 {Analyzer.FormatSize(img.TotalPresentBytes())} · " +
                                  (img.Header.FastMode ? "极速镜像" : "完整镜像") + (meta.DualBoot ? " · 双启动" : "");
                    Dispatcher.Invoke(() =>
                    {
                        ImageInfo.Text = info;
                        AppendLog("载入镜像：" + path);
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => { ImageInfo.Text = "镜像读取失败：" + ex.Message; });
                }
            });
        }

        private async void BtnWrite_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            string image = ImagePath.Text?.Trim();
            if (string.IsNullOrWhiteSpace(image) || !File.Exists(image)) { MessageBox.Show("请先选择有效的镜像文件。"); return; }
            UpdateTargets();
            if (_targets.Count == 0) { MessageBox.Show("请在左侧勾选至少一个目标 U 盘（系统盘会被自动忽略）。"); return; }

            var opt = new RestoreOptions
            {
                VerifyAfterWrite = ChkVerify.IsChecked == true,
                RefreshIdentity = ChkRefreshId.IsChecked == true,
                StrictZeroAbsent = ChkStrict.IsChecked == true
            };
            var confirm = MessageBox.Show(
                $"即将写入 {_targets.Count} 个目标：\r\n{string.Join("、", _targets.Select(t => "盘" + t.Info.Number))}\r\n\r\n目标盘上的所有数据将被覆盖，确定继续？",
                "确认写入", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.OK) return;

            _cts = new CancellationTokenSource();
            SetBusy(true, "写入中…");
            BtnCancelWrite.IsEnabled = true;
            OverallProgress.Value = 0;
            foreach (var t in _targets) { t.Percent = 0; t.Status = "排队"; t.Speed = "-"; t.Detail = ""; }
            AppendLog($"开始并发写入：{image} → {_targets.Count} 个目标，校验={opt.VerifyAfterWrite}，刷新身份={opt.RefreshIdentity}，严格={opt.StrictZeroAbsent}");

            var percents = new Dictionary<int, double>();
            var startTime = DateTime.Now;
            var tasks = _targets.Select(async t =>
            {
                double last = 0;
                var progress = new Progress<RestoreProgress>(p =>
                {
                    t.Percent = p.Percent;
                    t.Status = p.Phase;
                    t.Speed = Analyzer.FormatSize((long)p.BytesPerSecond) + "/s";
                    t.Detail = $"{Analyzer.FormatSize(p.BytesWritten)} / {Analyzer.FormatSize(p.TotalBytes)}";
                    percents[t.Info.Number] = p.Percent;
                    OverallProgress.Value = percents.Values.DefaultIfEmpty(0).Average();
                });
                try
                {
                    using (var dev = RawDisk.Open(t.Info.Number, true))
                    {
                        var reader = ImageReader.Open(image);
                        var res = RestoreEngine.Run(dev, reader, t.Info, opt, progress, _cts.Token);
                        t.Percent = 100;
                        t.Status = res.Verified ? "完成（已校验）" : "完成";
                        t.Detail = $"{Analyzer.FormatSize(res.BytesWritten)} · {res.DurationMs / 1000.0:F1}s";
                        percents[t.Info.Number] = 100;
                        OverallProgress.Value = percents.Values.DefaultIfEmpty(0).Average();
                        Dispatcher.Invoke(() =>
                        {
                            AppendLog($"盘{t.Info.Number} 完成：{Analyzer.FormatSize(res.BytesWritten)}，{res.DurationMs / 1000.0:F1}s" + (opt.RefreshIdentity ? "，身份已刷新" : ""));
                            foreach (var l in res.Log.Where(x => x.Contains("GUID") || x.Contains("签名") || x.Contains("序列号")))
                                AppendLog("   · " + l);
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    t.Status = "已取消";
                }
                catch (Exception ex)
                {
                    t.Status = "失败";
                    t.Detail = ex.Message;
                    t.Percent = 0;
                    Dispatcher.Invoke(() => AppendLog($"盘{t.Info.Number} 失败：{ex.Message}"));
                }
            }).ToArray();

            try
            {
                await Task.WhenAll(tasks);
                int ok = _targets.Count(t => t.Status.StartsWith("完成"));
                int fail = _targets.Count(t => t.Status == "失败");
                WriteStatus.Text = $"写入结束：成功 {ok}，失败 {fail}，总用时 {(DateTime.Now - startTime).TotalMinutes:F1} 分钟";
                StatusText.Text = WriteStatus.Text;
                AppendLog(WriteStatus.Text);
                if (ok > 0 && ChkRefreshId.IsChecked == true)
                {
                    AfterWriteHintText.Text = "身份已逐盘随机刷新：每支 U 盘的磁盘签名 / GPT GUID / 分区 GUID / 卷序列号都不同，Windows 不会把多支盘误认成同一支。" +
                        "\n验证建议：全部写完后拔掉所有盘，再逐支插入（一次只插一支），确认 PE 能正常启动、资源管理器盘符正常，再插下一支。Windows 会缓存磁盘签名与盘符，一次插入多支容易互相顶替。";
                    AfterWriteHint.Visibility = Visibility.Visible;
                    AppendLog("提示：请拔掉全部目标盘，改为一次只插一支进行启动验证；每支盘的磁盘签名/GPT GUID/卷序列号均已独立随机生成。");
                }
                else if (ok > 0)
                {
                    AfterWriteHintText.Text = "未刷新身份：本次写入的所有 U 盘磁盘签名、GUID、卷序列号完全一致，同时插入会冲突。" +
                        "\n请务必一次只插一支使用，或重新写入时勾选「刷新磁盘签名 / 分区 GUID / 卷序列号」。";
                    AfterWriteHint.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                BtnCancelWrite.IsEnabled = false;
                SetBusy(false, "");
            }
        }

        private void BtnCancelWrite_Click(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
            WriteStatus.Text = "正在停止…（已写入的数据会保留，目标盘可能处于不完整状态）";
        }

        private void SetBusy(bool busy, string status)
        {
            _busy = busy;
            BtnAnalyze.IsEnabled = !busy;
            BtnBackup.IsEnabled = !busy;
            BtnWrite.IsEnabled = !busy;
            BtnRefresh.IsEnabled = !busy;
            DiskList.IsEnabled = !busy;
            if (!string.IsNullOrEmpty(status)) StatusText.Text = status;
        }
    }
}
