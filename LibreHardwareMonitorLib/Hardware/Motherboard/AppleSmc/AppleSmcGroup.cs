using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LibreHardwareMonitor.Hardware.Motherboard.AppleSmc
{
    internal sealed class AppleSmcGroup : IGroup, IDisposable
    {
        private readonly List<IHardware> _hardware = new();
        private readonly string _report;

        public AppleSmcGroup(ISettings settings)
        {
            var device = new AppleSmcDevice();
            if (!device.Open())
            {
                _report = $"Apple SMC: Open failed (Win32 error {device.LastError}).\n";
                device.Dispose();
                return;
            }

            var hw = new AppleSmcHardware(device, settings);
            _hardware.Add(hw);
            _report = $"Apple SMC: Active, sensors={hw.Sensors.Length}. {hw.DiagLog}\n";
        }

        public IReadOnlyList<IHardware> Hardware => _hardware;

        public string GetReport() => _report;

        public void Close()
        {
            foreach (IHardware hw in _hardware)
                if (hw is AppleSmcHardware smcHw)
                    smcHw.Close();
        }

        public void Dispose() => Close();
    }

    internal sealed class AppleSmcHardware : Hardware
    {
        private readonly AppleSmcDevice _dev;
        private readonly List<SmcSensorEntry> _entries = new();
        private readonly Sensor _fanRpmSensor;
        private readonly uint _f0AcKey;
        private readonly bool _hasFan;
        public string DiagLog { get; private set; } = string.Empty;

        private struct SmcSensorEntry
        {
            public uint Key;
            public Sensor Sensor;
            public SensorType Type;
        }

        private static readonly (string Key, string Name, SensorType Type)[] KnownKeys =
        {
            ("TC0D", "CPU Die (TC0D)", SensorType.Temperature),
            ("TC0H", "CPU Heatsink (TC0H)", SensorType.Temperature),
            ("TC0P", "CPU Proximity (TC0P)", SensorType.Temperature),
            ("TC1P", "CPU Core 1 Proximity (TC1P)", SensorType.Temperature),
            ("TN0P", "Northbridge Proximity (TN0P)", SensorType.Temperature),
            ("TN1P", "Northbridge 2 Proximity (TN1P)", SensorType.Temperature),
            ("TA0P", "Ambient Air (TA0P)", SensorType.Temperature),
            ("VC0C", "CPU Core Voltage (VC0C)", SensorType.Voltage),
            ("IC0C", "CPU Core Current (IC0C)", SensorType.Current),
            ("PC0C", "CPU Core Power (PC0C)", SensorType.Power),
            ("IM0R", "Memory Rail Current (IM0R)", SensorType.Current),
            ("PM0R", "Memory Rail Power (PM0R)", SensorType.Power),
            ("IN0R", "Northbridge Current (IN0R)", SensorType.Current),
            ("PN0R", "Northbridge Power (PN0R)", SensorType.Power),
        };

        public AppleSmcHardware(AppleSmcDevice dev, ISettings settings)
            : base("Apple SMC", new Identifier("applesmc"), settings)
        {
            _dev = dev;
            DiscoverSensors();

            _f0AcKey = AppleSmcDevice.MakeKey("F0Ac");
            if (_dev.ReadNumber(_f0AcKey, out double rpm, out string fanDiag) && rpm >= 0 && rpm < 20000)
            {
                _hasFan = true;
                _fanRpmSensor = new Sensor("Master Fan", 0, SensorType.Fan, this, settings);
                ActivateSensor(_fanRpmSensor);
            }
            else
            {
                DiagLog += $"[F0Ac: {fanDiag}] ";
            }

            Update();
        }

        public override HardwareType HardwareType => HardwareType.Motherboard;

        private void DiscoverSensors()
        {
            int tIdx = 0, vIdx = 0, cIdx = 0, pIdx = 0;

            foreach (var item in KnownKeys)
            {
                uint key = AppleSmcDevice.MakeKey(item.Key);
                if (!_dev.ReadNumber(key, out double val, out string diag))
                {
                    if (item.Key == "TC0D")
                        DiagLog += $"[TC0D: {diag}] ";
                    continue;
                }

                if (!IsPlausible(item.Type, val))
                    continue;

                int idx = item.Type switch
                {
                    SensorType.Temperature => tIdx++,
                    SensorType.Voltage => vIdx++,
                    SensorType.Current => cIdx++,
                    SensorType.Power => pIdx++,
                    _ => 0
                };

                var sensor = new Sensor(item.Name, idx, item.Type, this, _settings);
                ActivateSensor(sensor);
                _entries.Add(new SmcSensorEntry { Key = key, Sensor = sensor, Type = item.Type });
            }
        }

        public override void Update()
        {
            if (!_dev.IsOpen)
                return;

            foreach (var e in _entries)
            {
                if (_dev.ReadNumber(e.Key, out double v, out _) && IsPlausible(e.Type, v))
                    e.Sensor.Value = (float)v;
            }

            if (_hasFan && _dev.ReadNumber(_f0AcKey, out double rpm, out _) && rpm >= 0 && rpm < 20000)
                _fanRpmSensor.Value = (float)rpm;
        }

        public override void Close()
        {
            _dev.Dispose();
            base.Close();
        }

        private static bool IsPlausible(SensorType type, double v) => type switch
        {
            SensorType.Temperature => v > 1.0 && v < 125.0,
            SensorType.Voltage => v > 0.01 && v < 30.0,
            SensorType.Current => v > 0.005 && v < 40.0,
            SensorType.Power => v > 0.05 && v < 300.0,
            _ => false
        };
    }

    internal sealed class AppleSmcDevice : IDisposable
    {
        private const uint IOCTL_SMC_READ_KEY = 0x220000;
        private const uint IOCTL_SMC_GET_KEY_INFO = 0x22000C;

        private SafeFileHandle _handle;
        public int LastError { get; private set; }

        public bool IsOpen => _handle != null && !_handle.IsInvalid && !_handle.IsClosed;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode,
            byte[] lpInBuffer, uint nInBufferSize,
            byte[] lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        public bool Open()
        {
            _handle = CreateFile(@"\\.\APPLESMC", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            if (!IsOpen)
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }
            return true;
        }

        public static uint MakeKey(string s)
        {
            byte[] b = { 0x20, 0x20, 0x20, 0x20 };
            for (int i = 0; i < 4 && i < s.Length; i++)
                b[i] = (byte)s[i];
            return BitConverter.ToUInt32(b, 0);
        }

        public bool GetKeyInfo(uint key, out byte dataSize, out string dataType, out string err)
        {
            dataSize = 0;
            dataType = string.Empty;
            err = string.Empty;
            if (!IsOpen) { err = "closed"; return false; }

            byte[] inBuf = BitConverter.GetBytes(key);
            byte[] outBuf = new byte[8];
            if (!DeviceIoControl(_handle, IOCTL_SMC_GET_KEY_INFO, inBuf, 4, outBuf, 6, out uint ret, IntPtr.Zero))
            {
                err = $"ioctl_info_err={Marshal.GetLastWin32Error()}";
                return false;
            }
            if (ret != 6)
            {
                err = $"ioctl_info_ret={ret}";
                return false;
            }

            dataSize = outBuf[0];
            dataType = Encoding.ASCII.GetString(outBuf, 1, 4).TrimEnd(' ', '\0');
            return true;
        }

        private bool ReadRaw(uint key, byte size, out byte[] data, out string err)
        {
            data = Array.Empty<byte>();
            err = string.Empty;
            if (!IsOpen || size == 0 || size > 32) { err = $"bad_size={size}"; return false; }

            byte[] inBuf = new byte[5];
            Array.Copy(BitConverter.GetBytes(key), 0, inBuf, 0, 4);
            inBuf[4] = size;

            byte[] outBuf = new byte[32];
            if (!DeviceIoControl(_handle, IOCTL_SMC_READ_KEY, inBuf, 5, outBuf, 32, out uint ret, IntPtr.Zero))
            {
                err = $"ioctl_read_err={Marshal.GetLastWin32Error()}";
                return false;
            }
            if (ret == 0)
            {
                err = "ioctl_read_ret=0";
                return false;
            }

            data = new byte[ret];
            Array.Copy(outBuf, data, ret);
            return true;
        }

        public bool ReadNumber(uint key, out double value, out string diag)
        {
            value = 0;
            if (!GetKeyInfo(key, out byte size, out string type, out diag))
                return false;
            if (!ReadRaw(key, size, out byte[] d, out diag))
                return false;

            if (type is "ui8" or "ui16" or "ui32")
            {
                ulong v = 0;
                for (int i = 0; i < d.Length; i++) v = (v << 8) | d[i];
                value = v;
                return true;
            }
            if (type is "si8" or "si16" or "si32")
            {
                long v = 0;
                for (int i = 0; i < d.Length; i++) v = (v << 8) | d[i];
                long sign = 1L << (d.Length * 8 - 1);
                if ((v & sign) != 0) v -= (sign << 1);
                value = v;
                return true;
            }
            if (type == "flt" && d.Length == 4)
            {
                value = BitConverter.ToSingle(d, 0);
                return true;
            }
            if (d.Length == 2 && type.Length == 4 && (type[0] == 's' || type[0] == 'f') && type[1] == 'p')
            {
                int frac = Uri.FromHex(type[3]);
                double scale = 1 << frac;
                if (type[0] == 's')
                {
                    short raw = (short)((d[0] << 8) | d[1]);
                    value = raw / scale;
                }
                else
                {
                    ushort raw = (ushort)((d[0] << 8) | d[1]);
                    value = raw / scale;
                }
                return true;
            }

            diag = $"unknown_type='{type}'_size={size}";
            return false;
        }

        public void Dispose()
        {
            if (IsOpen)
                _handle.Dispose();
        }
    }
}
