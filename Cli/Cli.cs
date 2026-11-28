using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UsbClone.Core;

namespace UsbClone.Cli
{
    internal static class Cli
    {
        private static TextWriter _out = Console.Out;
        private static TextWriter _err = Console.Error;
        private static StreamWriter _logFile;

        public static int Run(string[] args)
        {
            try
            {
                SetupConsole(args);
                if (args.Length == 0) return 2;
                string cmd = args[0].ToLowerInvariant();
                switch (cmd)
                {
                    case "--list": return List(args);
                    case "--analyze": return Analyze(args);
                    case "--backup": return Backup(args);
                    case "--write": return Write(args);
                    case "--imageinfo": return ImageInfo(args);
                    case "--volumes": return VolumeList();
                    case "--bitmaptest": return BitmapTest(args);
                    case "--selftest": return SelfTestCmd(args);
                    case "--help":
                    case "-h": Help(); return 0;
                    default:
                        _err.WriteLine("未知命令：" + cmd);
                        Help();
                        return 2;
                }
            }
            catch (Exception ex)
            {
                _err.WriteLine("错误：" + ex.Message);
                return 1;
            }
            finally
            {
                try { _logFile?.Flush(); _logFile?.Dispose(); } catch { }
            }
        }

        private static void SetupConsole(string[] args)
        {
            int i = Array.FindIndex(args, a => a.Equals("--log", StringComparison.OrdinalIgnoreCase));
            if (i >= 0 && i + 1 < args.Length)
            {
                _logFile = new StreamWriter(args[i + 1], false, System.Text.Encoding.UTF8) { AutoFlush = true };
                _out = new TeeWriter(Console.Out, _logFile);
                _err = new TeeWriter(Console.Error, _logFile);
            }
            Console.SetOut(_out);
        }

        private sealed class TeeWriter : TextWriter
        {
            private readonly TextWriter _a, _b;
            public TeeWriter(TextWriter a, TextWriter b) { _a = a; _b = b; }
            public override System.Text.Encoding Encoding => _a.Encoding;
            public override void Write(char value) { _a.Write(value); _b.Write(value); }
            public override void Write(string value) { _a.Write(value); _b.Write(value); }
            public override void WriteLine(string value) { _a.WriteLine(value); _b.WriteLine(value); }
            public override void Flush() { _a.Flush(); _b.Flush(); }
        }

        private static void Help()
        {
            _out.WriteLine(@"USBClone 命令行
  --list [--all]                       列出磁盘（--all 含内置盘）
  --analyze <盘号>                     分析分区/隐藏区/表外数据
  --backup <盘号> --out <镜像> [--fast] [--log <文件>]
  --write <镜像> --to <盘号,盘号> [--verify] [--strict] [--no-id] [--jobs N] [--allow-internal]
  --imageinfo <镜像>                   查看镜像信息
  --selftest                           无硬件端到端自检
  --log <文件>                         同时把输出写入文件");
        }

        private static int List(string[] args)
        {
            bool all = args.Any(a => a.Equals("--all", StringComparison.OrdinalIgnoreCase));
            var disks = DiskEnumerator.Enumerate(all, s => _out.WriteLine(s));
            _out.WriteLine($"{"盘",-3} {"型号",-24} {"容量",-10} {"总线",-6} {"分区表",-8} {"分区",-5} 说明");
            foreach (var d in disks.OrderBy(x => x.Number))
            {
                string note = d.IsSystemDisk ? "系统盘" : "";
                _out.WriteLine($"{d.Number,-3} {Trim(d.Model, 24),-24} {Analyzer.FormatSize(d.Size),-10} {d.BusName,-6} {(d.Map.Style == DiskStyle.Gpt ? "GPT" : d.Map.Style == DiskStyle.Mbr ? "MBR" : "RAW"),-8} {d.Partitions.Count,-5} {note}");
                foreach (var p in d.Partitions)
                {
                    _out.WriteLine($"      #{p.Raw.Start / 1024 / 1024 / 1024.0:F2}GB  {Analyzer.FormatSize(p.Length),-9} {p.FileSystem,-8} {(p.Letter.Length > 0 ? p.Letter : "-"),-3} {p.Raw.TypeText,-16} {(p.IsHidden ? "隐藏: " + string.Join("；", p.HiddenReasons) : "")}");
                }
            }
            return 0;
        }

        private static string Trim(string s, int n)
        {
            if (s == null) return "";
            s = s.Trim();
            return s.Length <= n ? s : s.Substring(0, n - 1) + "…";
        }

        private static DiskInfo GetDisk(int number)
        {
            var disks = DiskEnumerator.Enumerate(true);
            var d = disks.FirstOrDefault(x => x.Number == number);
            if (d == null) throw new IOException("磁盘 " + number + " 不存在或无法访问");
            return d;
        }

        private static int Analyze(string[] args)
        {
            if (args.Length < 2) throw new IOException("缺少盘号");
            int n = int.Parse(args[1]);
            var disk = GetDisk(n);
            using (var dev = RawDisk.Open(n, false))
            {
                var an = Analyzer.Analyze(disk, dev, i => { });
                _out.WriteLine($"磁盘 {n}：{disk.Model}  {Analyzer.FormatSize(disk.Size)}  {an.StyleText}");
                foreach (var p in disk.Partitions.OrderBy(x => x.Start))
                {
                    _out.WriteLine($"  分区 @{p.Start / 1024 / 1024 / 1024.0:F3}GB  {Analyzer.FormatSize(p.Length),-9} {p.FileSystem,-8} {(p.Letter.Length > 0 ? p.Letter : "无盘符"),-5} {p.Raw.TypeText}");
                    foreach (var r in p.HiddenReasons) _out.WriteLine("        隐藏特征：" + r);
                }
                foreach (var g in an.Gaps)
                {
                    _out.WriteLine($"  空隙 @{g.Start / 1024 / 1024 / 1024.0:F3}GB  {Analyzer.FormatSize(g.Length),-9} 已扫描 {Analyzer.FormatSize(g.ScannedBytes)} 非零 {Analyzer.FormatSize(g.NonZeroBytes)} 可疑引导扇区 {g.SuspiciousBootSectors}" + (g.Truncated ? "（大空隙抽样扫描）" : ""));
                }
                _out.WriteLine($"  完整读取 {Analyzer.FormatSize(an.FullReadBytes)}，极速模式预计读取 {Analyzer.FormatSize(an.FastReadBytes)}，双启动={an.DualBoot}");
                foreach (var note in an.Notes) _out.WriteLine("  提示：" + note);
            }
            return 0;
        }

        private static string Arg(string[] args, string name)
        {
            int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (i < 0 || i + 1 >= args.Length) return null;
            return args[i + 1];
        }

        private static bool Flag(string[] args, string name) =>
            args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

        private static int Backup(string[] args)
        {
            if (args.Length < 2) throw new IOException("缺少盘号");
            int n = int.Parse(args[1]);
            string outPath = Arg(args, "--out");
            if (string.IsNullOrWhiteSpace(outPath)) throw new IOException("缺少 --out 镜像路径");
            bool fast = Flag(args, "--fast");
            var disk = GetDisk(n);
            using (var dev = RawDisk.Open(n, false))
            {
                _out.WriteLine($"分析磁盘 {n} …");
                var an = Analyzer.Analyze(disk, dev, i => { });
                _out.WriteLine($"完整 {Analyzer.FormatSize(an.FullReadBytes)} / 极速 {Analyzer.FormatSize(an.FastReadBytes)}，隐藏分区 {disk.HiddenCount} 个，表外数据 {Analyzer.FormatSize(an.GapDataBytes)}");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                BackupEngine.Run(dev, disk, an, outPath, fast, new Progress<BackupProgress>(p =>
                {
                    _out.WriteLine($"  {p.Phase} {p.Percent}%  已读 {Analyzer.FormatSize(p.BytesRead)} / {Analyzer.FormatSize(p.TotalToRead)}  有效 {Analyzer.FormatSize(p.PresentBytes)}  {Analyzer.FormatSize((long)p.BytesPerSecond)}/s");
                }), default);
                _out.WriteLine($"备份完成：{outPath}  {Analyzer.FormatSize(new FileInfo(outPath).Length)}  用时 {sw.Elapsed.TotalSeconds:F1}s");
            }
            return 0;
        }

        private static int BitmapTest(string[] args)
        {
            int n = args.Length > 1 ? int.Parse(args[1]) : 5;
            var disk = GetDisk(n);
            foreach (var p in disk.Partitions)
            {
                if (p.Volume == null) { _out.WriteLine($@"分区 @{p.Start} 无卷对象"); continue; }
                long slcn, tc;
                var bm = Volumes.TryGetBitmap(p.Volume.VolumePath, p.Length / (p.Boot?.ClusterSize ?? 4096) + 1024, out tc);
                long alloc = 0;
                if (bm != null) for (long i = 0; i < tc; i++) if (Volumes.BitmapBit(bm, i)) alloc++;
                _out.WriteLine($@"分区 @{p.Start} vol={p.Volume.VolumePath} fs={p.Boot?.FileSystem} cluster={p.Boot?.ClusterSize} bm={(bm == null ? "null" : bm.Length + "B")} totalClusters={tc} alloc={alloc} bytes={alloc * (p.Boot?.ClusterSize ?? 0)} err={Volumes.LastError}");
            }
            return 0;
        }

        private static int VolumeList()
        {
            foreach (var v in Volumes.QueryAll())
            {
                _out.WriteLine($"{v.VolumePath}  letter={v.Letter}  fs={v.FileSystem}  disk={v.DiskNumber}  start={v.StartOffset}  len={v.ExtentLength}  mounts={string.Join("|", v.MountPoints)}");
            }
            return 0;
        }

        private static int ImageInfo(string[] args)
        {
            if (args.Length < 2) throw new IOException("缺少镜像路径");
            var img = ImageReader.Open(args[1]);
            var h = img.Header;
            _out.WriteLine($"镜像：{args[1]}  {Analyzer.FormatSize(img.FileLength)}");
            _out.WriteLine($"源磁盘容量 {Analyzer.FormatSize(h.DiskSize)}  扇区 {h.SectorSize}  块 {h.BlockSize / 1024}KB  块数 {h.TotalBlocks}  有效块 {h.PresentBlocks}  模式 {(h.FastMode ? "极速" : "完整")}");
            _out.WriteLine($"分区表 {img.Meta.Style}  MBR签名 0x{img.Meta.DiskSignature:X8}  GPT GUID {img.Meta.DiskGuid}");
            foreach (var p in img.Meta.Partitions)
                _out.WriteLine($"  分区 @{p.Start / 1024 / 1024 / 1024.0:F3}GB {Analyzer.FormatSize(p.Length),-9} {p.Fs,-8} {p.Type,-16} {(p.Hidden ? "隐藏 " + p.Reasons : "")}");
            foreach (var note in img.Meta.Notes) _out.WriteLine("  提示：" + note);
            return 0;
        }

        private static int Write(string[] args)
        {
            string image = args.Length > 1 ? args[1] : null;
            string to = Arg(args, "--to");
            if (image == null || to == null) throw new IOException("用法：--write <镜像> --to 5,6,7");
            var targets = to.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.Parse(s.Trim())).Distinct().ToList();
            bool verify = Flag(args, "--verify");
            bool strict = Flag(args, "--strict");
            bool noId = Flag(args, "--no-id");
            bool allowInternal = Flag(args, "--allow-internal");
            int jobs = int.Parse(Arg(args, "--jobs") ?? "6");

            var imgMain = ImageReader.Open(image);
            _out.WriteLine($"镜像 {Analyzer.FormatSize(imgMain.FileLength)}，源盘 {Analyzer.FormatSize(imgMain.Header.DiskSize)}，目标 {targets.Count} 个，并发 {jobs}");

            var results = new System.Collections.Concurrent.ConcurrentDictionary<int, RestoreResult>();
            var errors = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();
            var lastPct = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
            var sem = new SemaphoreSlim(jobs);
            var tasks = targets.Select(async n =>
            {
                await sem.WaitAsync();
                try
                {
                    var disk = GetDisk(n);
                    if (!disk.IsUsb && !allowInternal) throw new IOException("磁盘 " + n + " 不是 USB 设备，未加 --allow-internal");
                    using (var dev = RawDisk.Open(n, true))
                    {
                        var reader = ImageReader.Open(image);
                        var opt = new RestoreOptions { VerifyAfterWrite = verify, StrictZeroAbsent = strict, RefreshIdentity = !noId };
                        var res = RestoreEngine.Run(dev, reader, disk, opt, new Progress<RestoreProgress>(p =>
                        {
                            int pct = p.Percent;
                            int old = lastPct.GetOrAdd(n, -1);
                            if (pct != old && (pct % 5 == 0 || pct >= 100))
                            {
                                lastPct[n] = pct;
                                _out.WriteLine($"  盘{n} {p.Phase} {pct}% {Analyzer.FormatSize(p.BytesWritten)}/{Analyzer.FormatSize(p.TotalBytes)} {Analyzer.FormatSize((long)p.BytesPerSecond)}/s");
                            }
                        }), default);
                        results[n] = res;
                        _out.WriteLine($"  盘{n} 完成：{res.Message}，{Analyzer.FormatSize(res.BytesWritten)}，{res.DurationMs / 1000.0:F1}s"
                            + (res.Verified ? "，已校验" : "") + (opt.RefreshIdentity ? "，身份已刷新" : ""));
                        foreach (var l in res.Log.Where(x => x.Contains("GUID") || x.Contains("签名") || x.Contains("序列号")))
                            _out.WriteLine("      " + l);
                    }
                }
                catch (Exception ex) { errors[n] = ex.Message; _out.WriteLine($"  盘{n} 失败：{ex.Message}"); }
                finally { sem.Release(); }
            }).ToArray();
            Task.WaitAll(tasks);

            _out.WriteLine($"完成：成功 {results.Count}，失败 {errors.Count}");
            if (results.Count > 0)
            {
                if (noId)
                    _out.WriteLine("注意：本次未刷新身份，所有盘的磁盘签名/GUID/卷序列号相同，请一次只插一支使用。");
                else
                    _out.WriteLine("验证建议：拔掉全部目标盘，一次只插一支确认 PE 启动与盘符正常，再插下一支（各盘签名/GUID/序列号已独立随机生成）。");
            }
            return errors.Count == 0 ? 0 : 1;
        }

        private static int SelfTestCmd(string[] args)
        {
            string dir = Path.Combine(Path.GetTempPath(), "usbclone-selftest-" + DateTime.Now.ToString("HHmmss"));
            bool ok = SelfTest.Run(dir, s => _out.WriteLine(s));
            return ok ? 0 : 1;
        }
    }
}
