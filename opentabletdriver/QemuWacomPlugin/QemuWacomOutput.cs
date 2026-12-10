using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Attributes;
using OpenTabletDriver.Plugin.Output;
using OpenTabletDriver.Plugin.Tablet;

namespace QemuWacomPlugin
{
    [PluginName("QEMU Wacom PenPartner")]
    public sealed class QemuWacomOutput : IOutputMode, IDisposable
    {
        private const byte PacketMagic = 0x57; // 'W'
        private const int WacomMaxX = 5040;
        private const int WacomMaxY = 3780;

        private readonly byte[] _packet = new byte[7];
        private readonly object _socketLock = new();
        private Socket? _socket;
        private DateTime _lastConnectAttempt = DateTime.MinValue;
        private bool _eraserActive;
        private bool _disposed;

        [Property("Socket Endpoint"), DefaultPropertyValue("unix:/tmp/otd-wacom.sock"),
         ToolTip("Either unix:/path/to.sock or host:port (e.g. 127.0.0.1:5555)")]
        public string SocketEndpoint { get; set; } = "unix:/tmp/otd-wacom.sock";

        [Property("Min Contact Pressure"), DefaultPropertyValue(-120),
         ToolTip("PenPartner signed pressure byte (-127..127) when tip touches. Use -120 for full dynamic range or 0 if guest driver requires >= 0.")]
        public int MinContactPressure { get; set; } = -120;

        public TabletReference? Tablet { get; set; }

        public IList<IPositionedPipelineElement<IDeviceReport>> Elements { get; set; }
            = new List<IPositionedPipelineElement<IDeviceReport>>();

        public Matrix3x2 TransformationMatrix { get; set; } = Matrix3x2.Identity;
public bool DisablePressure { get; set; }

        public bool DisableTilt { get; set; }

        public event Action<IDeviceReport>? Emit
        {
            add { }
            remove { }
        }

        public void Consume(IDeviceReport value) => Read(value);

        public void Read(IDeviceReport report)
        {
            if (_disposed)
                return;

            if (report is IEraserReport eraserReport)
            {
                _eraserActive = eraserReport.Eraser;
            }

            if (report is not ITabletReport tabletReport)
                return;

            var digitizer = Tablet?.Properties.Specifications.Digitizer;
            var pen = Tablet?.Properties.Specifications.Pen;
            if (digitizer == null || digitizer.MaxX <= 0 || digitizer.MaxY <= 0)
                return;

            double normX = Math.Clamp(tabletReport.Position.X / digitizer.MaxX, 0.0, 1.0);
            double normY = Math.Clamp(tabletReport.Position.Y / digitizer.MaxY, 0.0, 1.0);

            ushort outX = (ushort)Math.Round(normX * WacomMaxX);
            ushort outY = (ushort)Math.Round(normY * WacomMaxY);

            uint maxPressure = pen?.MaxPressure ?? 0;
            bool touching = tabletReport.Pressure > 0 && maxPressure > 0;

            sbyte outPressure;
            if (!touching)
            {
                outPressure = -127;
            }
            else
            {
                int minP = Math.Clamp(MinContactPressure, -126, 127);
                double normP = Math.Clamp((double)tabletReport.Pressure / maxPressure, 0.0, 1.0);
                outPressure = (sbyte)Math.Clamp((int)Math.Round(minP + normP * (127 - minP)), -126, 127);
            }

            byte buttons = 0;
            if (touching)
                buttons |= 0x01; // Tip / Left
            if (tabletReport.PenButtons.Length > 0 && tabletReport.PenButtons[0])
                buttons |= 0x02; // Barrel button / Right
            if (_eraserActive || (tabletReport.PenButtons.Length > 1 && tabletReport.PenButtons[1]))
                buttons |= 0x04; // Eraser / Middle

            _packet[0] = PacketMagic;
            BinaryPrimitives.WriteUInt16LittleEndian(_packet.AsSpan(1, 2), outX);
            BinaryPrimitives.WriteUInt16LittleEndian(_packet.AsSpan(3, 2), outY);
            _packet[5] = unchecked((byte)outPressure);
            _packet[6] = buttons;

            SendPacket(_packet);
        }

        private void SendPacket(byte[] data)
        {
            lock (_socketLock)
            {
                if (_disposed)
                    return;

                if (_socket == null)
                {
                    if ((DateTime.UtcNow - _lastConnectAttempt).TotalSeconds < 1.0)
                        return;

                    _lastConnectAttempt = DateTime.UtcNow;
                    TryConnect();
                    if (_socket == null)
                        return;
                }

                try
                {
                    int sent = 0;
                    while (sent < data.Length)
                    {
                        int n = _socket.Send(data, sent, data.Length - sent, SocketFlags.None);
                        if (n <= 0)
                            throw new SocketException();
                        sent += n;
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("QemuWacom", $"Socket send failed: {ex.Message}", LogLevel.Debug);
                    CloseSocket();
                }
            }
        }

        private void TryConnect()
        {
            try
            {
                string target = (SocketEndpoint ?? string.Empty).Trim();
                Socket sock;

                if (target.StartsWith("unix:", StringComparison.OrdinalIgnoreCase))
                {
                    string path = target.Substring(5);
                    sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    sock.Connect(new UnixDomainSocketEndPoint(path));
                }
                else
                {
                    int colon = target.LastIndexOf(':');
                    if (colon <= 0 || !int.TryParse(target[(colon + 1)..], out int port))
                    {
                        Log.Write("QemuWacom", $"Invalid SocketEndpoint '{target}'", LogLevel.Error);
                        return;
                    }

                    string host = target[..colon];
                    IPAddress ip = IPAddress.TryParse(host, out var parsed)
                        ? parsed
                        : Dns.GetHostAddresses(host)[0];

                    sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    sock.NoDelay = true;
                    sock.Connect(new IPEndPoint(ip, port));
                }

                _socket = sock;
                Log.Write("QemuWacom", $"Connected to {target}", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Log.Write("QemuWacom", $"Connect failed: {ex.Message}", LogLevel.Debug);
                CloseSocket();
            }
        }

        private void CloseSocket()
        {
            try { _socket?.Dispose(); } catch { }
            _socket = null;
        }

        public void Dispose()
        {
            lock (_socketLock)
            {
                _disposed = true;
                CloseSocket();
            }
        }
    }
}
