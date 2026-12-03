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

        public AppleSmcGroup(ISettings settings)
        {
            var device = new AppleSmcDevice();
            if (!device.Open())
            {
                device.Dispose();
                return;
            }

            _hardware.Add(new AppleSmcHardware(device, settings));
        }

        public IReadOnlyList<IHardware> Hardware => _hardware;

        public string GetReport() => "Apple SMC (read-only) active.\n";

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

        private struct SmcSensorEntry
        {
            public uint Key;
            public Sensor Sensor;
            public SensorType Type;
        }

        public AppleSmcHardware(AppleSmcDevice dev, ISettings settings)
            : base("Apple SMC", new Identifier("applesmc"), settings)
        {
            _dev = dev;
            DiscoverSensors();

            _f0AcKey = AppleSmcDevice.MakeKey("F0Ac");
            if (_dev.ReadNumber(_f0AcKey, out double rpm) && rpm >= 0 && rpm < 20000)
            {
                _hasFan = true;
                _fanRpmSensor = new Sensor("Master Fan", 0, SensorType.Fan, this, settings);
                ActivateSensor(_fanRpmSensor);
            }

            Update();
        }

        public override HardwareType HardwareType => HardwareType.Motherboard;

        private void DiscoverSensors()
        {
            uint count = _dev.GetKeyCount();
            if (count == 0 || count > 4096)
                return;

            int tIdx = 0, vIdx = 0, cIdx = 0, pIdx = 0;

            for (uint i = 0; i < count; i++)
            {
                if (!_dev.GetKeyByIndex(i, out uint key))
                    continue;

                string name = AppleSmcDevice.KeyToString(key);
                if (name.Length < 2)
                    continue;

                SensorType type;
                switch (name[0])
                {
                    case 'T': type = SensorType.Temperature; break;
                    case 'V': type = SensorType.Voltage; break;
                    case 'I': type = SensorType.Current; break;
                    case 'P': type = SensorType.Power; break;
                    default: continue;
                }

                if (!_dev.ReadNumber(key, out double val) || !IsPlausible(type, val))
                    continue;

                int idx = type switch
                {
                    SensorType.Temperature => tIdx++,
                    SensorType.Voltage => vIdx++,
                    SensorType.Current => cIdx++,
                    SensorType.Power => pIdx++,
                    _ => 0
                };

                var sensor = new Sensor(DescribeKey(name), idx, type, this, _settings);
                ActivateSensor(sensor);
                _entries.Add(new SmcSensorEntry { Key = key, Sensor = sensor, Type = type });
            }
        }

        public override void Update()
        {
            if (!_dev.IsOpen)
                return;

            foreach (var e in _entries)
            {
                if (_dev.ReadNumber(e.Key, out double v) && IsPlausible(e.Type, v))
                    e.Sensor.Value = (float)v;
            }

            if (_hasFan && _dev.ReadNumber(_f0AcKey, out double rpm) && rpm >= 0 && rpm < 20000)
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

        private static string DescribeKey(string k) => k switch
        {
            "TC0D" => "CPU Die (TC0D)",
            "TC0H" => "CPU Heatsink (TC0H)",
            "TC0P" => "CPU Proximity (TC0P)",
            "TC1P" => "CPU Core 1 Proximity (TC1P)",
            "TN0P" => "Northbridge Proximity (TN0P)",
            "TN1P" => "Northbridge 2 Proximity (TN1P)",
            "TA0P" => "Ambient Air (TA0P)",
            "VC0C" => "CPU Core Voltage (VC0C)",
            "IC0C" => "CPU Core Current (IC0C)",
            "PC0C" => "CPU Core Power (PC0C)",
            "IM0R" => "Memory Rail Current (IM0R)",
            "PM0R" => "Memory Rail Power (PM0R)",
            "IN0R" => "Northbridge Current (IN0R)",
            "PN0R" => "Northbridge Power (PN0R)",
            _ => $"SMC {k}"
        };
    }

    internal sealed class AppleSmcDevice : IDisposable
    {
        private const uint IOCTL_SMC_READ_KEY = 0x220000;
        private const uint IOCTL_SMC_GET_KEY_BY_IDX = 0x220008;
        private const uint IOCTL_SMC_GET_KEY_INFO = 0x22000C;

        private SafeFileHandle _handle;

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
            _handle = CreateFile(@"\\.\APPLESMC", 0x80000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            return IsOpen;
        }

        public static uint MakeKey(string s)
        {
            byte[] b = { 0x20, 0x20, 0x20, 0x20 };
            for (int i = 0; i < 4 && i < s.Length; i++)
                b[i] = (byte)s[i];
            return BitConverter.ToUInt32(b, 0);
        }

        public static string KeyToString(uint raw)
        {
            byte[] b = BitConverter.GetBytes(raw);
            return Encoding.ASCII.GetString(b).TrimEnd(' ');
        }

        public bool GetKeyInfo(uint key, out byte dataSize, out string dataType)
        {
            dataSize = 0;
            dataType = string.Empty;
            if (!IsOpen) return false;

            byte[] inBuf = BitConverter.GetBytes(key);
            byte[] outBuf = new byte[8];
            if (!DeviceIoControl(_handle, IOCTL_SMC_GET_KEY_INFO, inBuf, 4, outBuf, 6, out uint ret, IntPtr.Zero) || ret != 6)
                return false;

            dataSize = outBuf[0];
            dataType = KeyToString(BitConverter.ToUInt32(outBuf, 1));
            return true;
        }

        public bool GetKeyByIndex(uint index, out uint key)
        {
            key = 0;
            if (!IsOpen) return false;

            byte[] inBuf = BitConverter.GetBytes(index);
            byte[] outBuf = new byte[4];
            if (!DeviceIoControl(_handle, IOCTL_SMC_GET_KEY_BY_IDX, inBuf, 4, outBuf, 4, out uint ret, IntPtr.Zero) || ret != 4)
                return false;

            key = BitConverter.ToUInt32(outBuf, 0);
            return true;
        }

        public uint GetKeyCount()
        {
            if (!ReadRaw(MakeKey("#KEY"), 4, out byte[] buf) || buf.Length != 4)
                return 0;
            return (uint)((buf[0] << 24) | (buf[1] << 16) | (buf[2] << 8) | buf[3]);
        }

        private bool ReadRaw(uint key, byte size, out byte[] data)
        {
            data = Array.Empty<byte>();
            if (!IsOpen || size == 0 || size > 32) return false;

            byte[] inBuf = new byte[5];
            Array.Copy(BitConverter.GetBytes(key), 0, inBuf, 0, 4);
            inBuf[4] = size;

            byte[] outBuf = new byte[32];
            if (!DeviceIoControl(_handle, IOCTL_SMC_READ_KEY, inBuf, 5, outBuf, 32, out uint ret, IntPtr.Zero) || ret == 0)
                return false;

            data = new byte[ret];
            Array.Copy(outBuf, data, ret);
            return true;
        }

        public bool ReadNumber(uint key, out double value)
        {
            value = 0;
            if (!GetKeyInfo(key, out byte size, out string type))
                return false;
            if (!ReadRaw(key, size, out byte[] d))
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
            return false;
        }

        public void Dispose()
        {
            if (IsOpen)
                _handle.Dispose();
        }
    }
}
