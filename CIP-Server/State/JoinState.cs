// ============================================================================
//  CIP-Server — Crestron CIP 协议模拟服务器（MIT License · 代码由 AI 辅助生成）
//  文件: State/JoinState.cs
//  说明: 全部 join（数字/模拟/串口）的当前状态，模拟器的心脏。
//        - 线程安全: 所有读写经 sync 锁保护（客户端网络线程 / UI 线程 / 定时器
//          线程都可能访问）
//        - 变更通知: Set* 方法在锁外触发 *Changed 事件。CipServer 订阅后把
//          数字/模拟变化（Local 与 Remote 都算）作为反馈输出广播给客户端，
//          串口变化仅广播 Local 来源；UI 面板订阅后刷新网格
//        - Update 回放: GetTouched* 返回被触碰过的 join 编号（升序），
//          注册后的全量状态回放据此生成
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using CipServerSim.Logging;

namespace CipServerSim.State
{
    /// <summary>join 状态的来源：Local=UI 手动设置，Remote=客户端报文</summary>
    public enum JoinSource { Local, Remote }

    /// <summary>
    /// 全部 join 的当前状态（数字/模拟/串口），线程安全。
    /// 状态变化通过事件通知 UI；服务器订阅事件并向客户端广播。
    /// </summary>
    public sealed class JoinState
    {
        const int PersistenceSignature = 0x4A535431;
        const int PersistenceVersion = 1;
        static readonly string PersistencePath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "joinstate.dat");

        readonly bool[] digital;
        readonly int[] analog;
        readonly string[] serial;
        readonly DateTime[] digitalTime, analogTime, serialTime;
        readonly string[] digitalInfo, analogInfo, serialInfo;
        readonly HashSet<int> digitalTouched = new HashSet<int>();
        readonly HashSet<int> analogTouched = new HashSet<int>();
        readonly HashSet<int> serialTouched = new HashSet<int>();
        readonly object sync = new object();

        public int DigitalCount { get; private set; }
        public int AnalogCount { get; private set; }
        public int SerialCount { get; private set; }

        /// <summary>数字 join 变化：join 号(1 基) / 新状态 / 来源 / 来源描述</summary>
        public event Action<int, bool, JoinSource, string> DigitalChanged;

        /// <summary>模拟 join 变化：join 号(1 基) / 新数值 / 来源 / 来源描述</summary>
        public event Action<int, int, JoinSource, string> AnalogChanged;

        /// <summary>串口 join 变化：join 号(1 基) / 新文本 / 来源 / 来源描述</summary>
        public event Action<int, string, JoinSource, string> SerialChanged;

        public JoinState(DeviceConfig cfg)
        {
            DigitalCount = cfg.DigitalJoins > 0 && cfg.DigitalJoins <= DeviceConfig.MaxDigitalJoins
                ? cfg.DigitalJoins : 256;
            AnalogCount = cfg.AnalogJoins > 0 && cfg.AnalogJoins <= DeviceConfig.MaxAnalogJoins
                ? cfg.AnalogJoins : 128;
            SerialCount = cfg.SerialJoins > 0 && cfg.SerialJoins <= DeviceConfig.MaxSerialJoins
                ? cfg.SerialJoins : 64;
            digital = new bool[DigitalCount];
            analog = new int[AnalogCount];
            serial = new string[SerialCount];
            digitalTime = new DateTime[DigitalCount];
            analogTime = new DateTime[AnalogCount];
            serialTime = new DateTime[SerialCount];
            digitalInfo = new string[DigitalCount];
            analogInfo = new string[AnalogCount];
            serialInfo = new string[SerialCount];
            LoadPersistedState();
        }

        // ---------------- 数字 ----------------

        /// <summary>设置数字 join；join 越界返回 false，成功后在锁外触发 DigitalChanged</summary>
        public bool SetDigital(int join, bool value, JoinSource src, string info)
        {
            if (join < 1 || join > DigitalCount)
            {
                Log.Info(string.Format("数字 join {0} 超出范围 (1-{1})", join, DigitalCount));
                return false;
            }
            lock (sync)
            {
                digital[join - 1] = value;
                digitalTime[join - 1] = DateTime.Now;
                digitalInfo[join - 1] = info ?? "";
                digitalTouched.Add(join);
                SavePersistedState();
            }
            var h = DigitalChanged;
            if (h != null) h(join, value, src, info);
            return true;
        }

        public bool GetDigital(int join)
        {
            lock (sync) { return join >= 1 && join <= DigitalCount && digital[join - 1]; }
        }

        public DateTime GetDigitalTime(int join)
        {
            lock (sync) { return join >= 1 && join <= DigitalCount ? digitalTime[join - 1] : DateTime.MinValue; }
        }

        public string GetDigitalInfo(int join)
        {
            lock (sync) { return join >= 1 && join <= DigitalCount ? digitalInfo[join - 1] : ""; }
        }

        // ---------------- 模拟 ----------------

        /// <summary>设置模拟 join；join 越界返回 false，数值自动收敛到 0-65535</summary>
        public bool SetAnalog(int join, int value, JoinSource src, string info)
        {
            if (join < 1 || join > AnalogCount)
            {
                Log.Info(string.Format("模拟 join {0} 超出范围 (1-{1})", join, AnalogCount));
                return false;
            }
            if (value < 0) value = 0;
            if (value > 65535) value = 65535;
            lock (sync)
            {
                analog[join - 1] = value;
                analogTime[join - 1] = DateTime.Now;
                analogInfo[join - 1] = info ?? "";
                analogTouched.Add(join);
                SavePersistedState();
            }
            var h = AnalogChanged;
            if (h != null) h(join, value, src, info);
            return true;
        }

        public int GetAnalog(int join)
        {
            lock (sync) { return join >= 1 && join <= AnalogCount ? analog[join - 1] : 0; }
        }

        public DateTime GetAnalogTime(int join)
        {
            lock (sync) { return join >= 1 && join <= AnalogCount ? analogTime[join - 1] : DateTime.MinValue; }
        }

        public string GetAnalogInfo(int join)
        {
            lock (sync) { return join >= 1 && join <= AnalogCount ? analogInfo[join - 1] : ""; }
        }

        // ---------------- 串口 ----------------

        /// <summary>设置串口 join 文本；join 越界返回 false，null 文本按空串处理</summary>
        public bool SetSerial(int join, string text, JoinSource src, string info)
        {
            if (join < 1 || join > SerialCount)
            {
                Log.Info(string.Format("串口 join {0} 超出范围 (1-{1})", join, SerialCount));
                return false;
            }
            lock (sync)
            {
                serial[join - 1] = text ?? "";
                serialTime[join - 1] = DateTime.Now;
                serialInfo[join - 1] = info ?? "";
                serialTouched.Add(join);
                SavePersistedState();
            }
            var h = SerialChanged;
            if (h != null) h(join, text ?? "", src, info);
            return true;
        }

        public string GetSerial(int join)
        {
            lock (sync) { return join >= 1 && join <= SerialCount ? (serial[join - 1] ?? "") : ""; }
        }

        public DateTime GetSerialTime(int join)
        {
            lock (sync) { return join >= 1 && join <= SerialCount ? serialTime[join - 1] : DateTime.MinValue; }
        }

        public string GetSerialInfo(int join)
        {
            lock (sync) { return join >= 1 && join <= SerialCount ? serialInfo[join - 1] : ""; }
        }

        // ---------------- 更新回放快照 ----------------

        public int[] GetTouchedDigital() { lock (sync) { return ToArray(digitalTouched); } }
        public int[] GetTouchedAnalog() { lock (sync) { return ToArray(analogTouched); } }
        public int[] GetTouchedSerial() { lock (sync) { return ToArray(serialTouched); } }

        static int[] ToArray(HashSet<int> set)
        {
            var list = new List<int>(set);
            list.Sort();
            return list.ToArray();
        }

        void LoadPersistedState()
        {
            if (!File.Exists(PersistencePath)) return;
            try
            {
                PersistedState state;
                using (var stream = File.OpenRead(PersistencePath))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadInt32() != PersistenceSignature ||
                        reader.ReadInt32() != PersistenceVersion)
                        throw new InvalidDataException("joinstate.dat 格式不受支持");

                    int digitalCount = ReadPersistedCount(reader, DeviceConfig.MaxDigitalJoins);
                    int analogCount = ReadPersistedCount(reader, DeviceConfig.MaxAnalogJoins);
                    int serialCount = ReadPersistedCount(reader, DeviceConfig.MaxSerialJoins);
                    state = new PersistedState
                    {
                        Digital = ReadDigital(reader, digitalCount),
                        Analog = ReadAnalog(reader, analogCount),
                        Serial = ReadSerial(reader, serialCount)
                    };
                }

                CopyDigital(state.Digital);
                CopyAnalog(state.Analog);
                CopySerial(state.Serial);
            }
            catch (Exception ex)
            {
                Log.Info("× joinstate.dat 加载失败，使用默认 join 状态: " + ex.Message);
            }
        }

        static int ReadPersistedCount(BinaryReader reader, int maximum)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maximum)
                throw new InvalidDataException("joinstate.dat 中的 join 数量无效");
            return count;
        }

        static PersistedDigital[] ReadDigital(BinaryReader reader, int count)
        {
            var result = new PersistedDigital[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = new PersistedDigital
                {
                    Value = reader.ReadBoolean(),
                    Time = DateTime.FromBinary(reader.ReadInt64()),
                    Info = reader.ReadString(),
                    Touched = reader.ReadBoolean()
                };
            }
            return result;
        }

        static PersistedAnalog[] ReadAnalog(BinaryReader reader, int count)
        {
            var result = new PersistedAnalog[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = new PersistedAnalog
                {
                    Value = reader.ReadInt32(),
                    Time = DateTime.FromBinary(reader.ReadInt64()),
                    Info = reader.ReadString(),
                    Touched = reader.ReadBoolean()
                };
            }
            return result;
        }

        static PersistedSerial[] ReadSerial(BinaryReader reader, int count)
        {
            var result = new PersistedSerial[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = new PersistedSerial
                {
                    Value = reader.ReadString(),
                    Time = DateTime.FromBinary(reader.ReadInt64()),
                    Info = reader.ReadString(),
                    Touched = reader.ReadBoolean()
                };
            }
            return result;
        }

        void CopyDigital(PersistedDigital[] saved)
        {
            int count = Math.Min(saved.Length, digital.Length);
            for (int i = 0; i < count; i++)
            {
                digital[i] = saved[i].Value;
                digitalTime[i] = saved[i].Time;
                digitalInfo[i] = saved[i].Info;
                if (saved[i].Touched) digitalTouched.Add(i + 1);
            }
        }

        void CopyAnalog(PersistedAnalog[] saved)
        {
            int count = Math.Min(saved.Length, analog.Length);
            for (int i = 0; i < count; i++)
            {
                analog[i] = saved[i].Value;
                analogTime[i] = saved[i].Time;
                analogInfo[i] = saved[i].Info;
                if (saved[i].Touched) analogTouched.Add(i + 1);
            }
        }

        void CopySerial(PersistedSerial[] saved)
        {
            int count = Math.Min(saved.Length, serial.Length);
            for (int i = 0; i < count; i++)
            {
                serial[i] = saved[i].Value;
                serialTime[i] = saved[i].Time;
                serialInfo[i] = saved[i].Info;
                if (saved[i].Touched) serialTouched.Add(i + 1);
            }
        }

        // Called while sync is held so concurrent join updates cannot persist out of order.
        void SavePersistedState()
        {
            string tempPath = PersistencePath + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(PersistenceSignature);
                    writer.Write(PersistenceVersion);
                    writer.Write(digital.Length);
                    writer.Write(analog.Length);
                    writer.Write(serial.Length);
                    WriteDigital(writer);
                    WriteAnalog(writer);
                    WriteSerial(writer);
                    writer.Flush();
                    stream.Flush(true);
                }

                if (File.Exists(PersistencePath))
                    File.Replace(tempPath, PersistencePath, null);
                else
                    File.Move(tempPath, PersistencePath);
            }
            catch (Exception ex)
            {
                Log.Info("× joinstate.dat 保存失败: " + ex.Message);
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception cleanupException)
                {
                    Log.Info("× joinstate.dat 临时文件清理失败: " + cleanupException.Message);
                }
            }
        }

        void WriteDigital(BinaryWriter writer)
        {
            for (int i = 0; i < digital.Length; i++)
            {
                writer.Write(digital[i]);
                writer.Write(digitalTime[i].ToBinary());
                writer.Write(digitalInfo[i] ?? "");
                writer.Write(digitalTouched.Contains(i + 1));
            }
        }

        void WriteAnalog(BinaryWriter writer)
        {
            for (int i = 0; i < analog.Length; i++)
            {
                writer.Write(analog[i]);
                writer.Write(analogTime[i].ToBinary());
                writer.Write(analogInfo[i] ?? "");
                writer.Write(analogTouched.Contains(i + 1));
            }
        }

        void WriteSerial(BinaryWriter writer)
        {
            for (int i = 0; i < serial.Length; i++)
            {
                writer.Write(serial[i] ?? "");
                writer.Write(serialTime[i].ToBinary());
                writer.Write(serialInfo[i] ?? "");
                writer.Write(serialTouched.Contains(i + 1));
            }
        }

        sealed class PersistedState
        {
            public PersistedDigital[] Digital;
            public PersistedAnalog[] Analog;
            public PersistedSerial[] Serial;
        }

        sealed class PersistedDigital
        {
            public bool Value;
            public DateTime Time;
            public string Info;
            public bool Touched;
        }

        sealed class PersistedAnalog
        {
            public int Value;
            public DateTime Time;
            public string Info;
            public bool Touched;
        }

        sealed class PersistedSerial
        {
            public string Value;
            public DateTime Time;
            public string Info;
            public bool Touched;
        }
    }
}
