// Copyright (c) 2021 Bitcraze
// Copyright (c) 2010-2019 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// Original source: https://github.com/bitcraze/renode-infrastructure/tree/crazyflie
// path: /renode-infrastructure/src/Emulator/Peripherals/Peripherals/Miscellaneous/CF_Syslink.cs

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;


namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    [AllowedTranslations(AllowedTranslation.WordToDoubleWord | AllowedTranslation.ByteToDoubleWord)]
    public class NRF51 : BasicDoubleWordPeripheral, IUART, IDisposable
    {
        // udpPort > 0 enables the radio link over UDP (CRTP datagrams, see the "Radio link over UDP" region).
        public NRF51(Machine machine, uint deck = 0, string firmwareVersion = "nRF-model", int udpRadioPort = 0, string udpBindAddress = "127.0.0.1") : base(machine)
        {
            this.firmwareVersion = firmwareVersion;
            this.batteryVoltage = 3.65f;
            this.batteryChargeCurrent = 0.0f;
            this.packetHandlers = new Dictionary<PacketType, Action<byte, byte[]>>
            {
                { PacketType.RadioRaw,            TransmitRadioPacket },
                { PacketType.RadioChannel,        SetChannel },
                { PacketType.RadioDataRate,       SetDataRate },
                { PacketType.RadioAddress,        SetAddress },
                { PacketType.RadioPower,          SetTransmitPower },
                { PacketType.RadioReady,          SetReady },

                { PacketType.PmBatteryAutoupdate, SetBatteryAutoUpdate },
                { PacketType.PmShutdownAck,       HandleShutdownAck },
                { PacketType.PmLedOn,             SetLedState },
                { PacketType.PmLedOff,            SetLedState },

                { PacketType.OwScan,              OneWireScan },
                { PacketType.OwRead,              OneWireRead },

                { PacketType.SysNrfVersion,    NrfVersion }
            };

            // Fake the 1-Wire memory read from decks.
            switch(deck)
            {
                case 1: // Flowdeck2
                    deckCount = 1;
                    deckData =
                    [
                        0x01, 0x00, 0x00, 0xEB, 0x04, 0x05, 0x06,
                        0x07, 0xBC, 0x0F, 0x89, 0x00, 0x00, 0xFF
                    ];
                    break;
                default: // No deck
                    deckCount = 0;
                    deckData = [];
                    break;
            }

            this.udpMachine = machine;      
            this.syslinkWriteThread = machine.ObtainManagedThread(WriteSyslink, TickFrequencyHz);
            this.syslinkWriteThread.Start();
            if(udpRadioPort > 0)
            {
                StartUdpRadioLink(udpBindAddress, udpRadioPort);
            }
        }

        // IUART input: one byte at a time from the STM32 side.
        public void WriteChar(byte value)
        {
            receiveFifo.Enqueue(value);

            // The fourth byte of a Syslink frame is its payload length.
            if(receiveFifo.Count == 4)
            {
                expectedPacketLength = receiveFifo.ToArray()[3] + 6;
            }

            if(expectedPacketLength > 0 && receiveFifo.Count == expectedPacketLength)
            {
                byte[] packet = [.. receiveFifo];
                if(packet.Length < 6 || packet[0] != 0xBC || packet[1] != 0xCF)
                {
                    this.Log(LogLevel.Warning, "Discarding malformed Syslink packet.");
                    receiveFifo.Clear();
                    expectedPacketLength = -1;
                    return;
                }
                UnwrapSyslink(packet, out byte packet_type, out byte payload_length, out byte[] payload, out byte[] checksum);
                HandlePacket(packet_type, payload);
                receiveFifo.Clear();
                expectedPacketLength = -1;
            }
        }

        private void HandlePacket(byte command, byte[] payload)
        {
            if (packetHandlers.TryGetValue((PacketType)command, out var handler))
            {
                handler(command, payload);
            }
            else {
                DefaultHandler(command, payload);
            };
            return;
        }

        private void DefaultHandler(byte command, byte[] payload)
        {
            this.Log(LogLevel.Warning, "Unhandled radio packet type: 0x{0:X2}", command);
        }

        private void TransmitRadioPacket(byte command, byte[] payload)
        {
            this.Log(LogLevel.Info, "Syslink packet received: {0}", BitConverter.ToString(WrapSyslink(command, payload)));
            SendRadioPacketToUdp(payload);
            RadioPacketReceived?.Invoke(payload);
        }

        private void SetChannel(byte command, byte[] payload)
        {
            if(payload.Length != 1)
            {
                LogMalformedPayload(command);
                return;
            }
            RadioChannel = 2400 + ReadUnsignedLittleEndian(payload);
            this.Log(LogLevel.Info, "Radio channel set to {0} MHz", RadioChannel);
            SendMessage(command, payload);
        }

        private void SetDataRate(byte command, byte[] payload)
        {
            if(payload.Length != 1)
            {
                LogMalformedPayload(command);
                return;
            }
            int rate = ReadUnsignedLittleEndian(payload);
            RadioDataRate = rate == 0 ? "250kbps" : rate == 1 ? "1Mbps" : rate == 2 ? "2Mbps" : "Unknown";
            this.Log(LogLevel.Info, "Radio datarate set to {0}", RadioDataRate);
            SendMessage(command, payload);
        }

        private void SetAddress(byte command, byte[] payload)
        {
            RadioAddress = (byte[])payload.Clone();
            this.Log(LogLevel.Info, "Radio address set to {0}", BitConverter.ToString(RadioAddress));
            SendMessage(command, payload);
        }

        private void SetTransmitPower(byte command, byte[] payload)
        {
            if(payload.Length != 1)
            {
                LogMalformedPayload(command);
                return;
            }
            RadioTransmitPower = unchecked((sbyte)payload[0]);
            this.Log(LogLevel.Info, "Radio transmit power set to {0} dBm", RadioTransmitPower);
            SendMessage(command, payload);
        }

        private void SetReady(byte command, byte[] payload)
        {
            RadioReady = true;
            this.Log(LogLevel.Info, "Radio ready");
            SendMessage(command, payload);
        }

        private void SetBatteryAutoUpdate(byte command, byte[] payload)
        {
            if(payload.Length != 0)
            {
                LogMalformedPayload(command);
                return;
            }
            BatteryAutoUpdate = true;
            byte[] batteryPayload = new byte[9];
            batteryPayload[0] = 0x00; // flags
            CopySingleLittleEndian(batteryVoltage, batteryPayload, 1);
            CopySingleLittleEndian(batteryChargeCurrent, batteryPayload, 5);
            SendMessage((byte)PacketType.PmBatteryState, batteryPayload);
            this.Log(LogLevel.Info, "Battery auto-update started");
        }

        public void SendShutdownRequest()
        {
            SendMessage((byte)PacketType.PmShutdownRequest, []);
        }

        private void HandleShutdownAck(byte command, byte[] payload)
        {
            if(payload.Length != 0)
            {
                LogMalformedPayload(command);
                return;
            }
            this.Log(LogLevel.Info, "Shutdown request acknowledged by STM32");
        }

        private void SetLedState(byte command, byte[] payload)
        {
            if(payload.Length != 0)
            {
                LogMalformedPayload(command);
                return;
            }
            switch(command)
            {
                case (byte)PacketType.PmLedOn:
                    LedOn = true;
                    this.Log(LogLevel.Info, "Power management LED turned on");
                    return;
                case (byte)PacketType.PmLedOff:
                    LedOn = false;
                    this.Log(LogLevel.Info, "Power management LED turned off");
                    return;
            }     
        }

        private void OneWireScan(byte command, byte[] payload)
        {
            SendMessage(command, [deckCount]);
            this.Log(LogLevel.Info, "OneWire scan request received");
        }

        private void OneWireRead(byte command, byte[] payload)
        {
            SendMessage(command, deckData);
            this.Log(LogLevel.Info, "OneWire read request received");
        }

        private void NrfVersion(byte command, byte[] payload)
        {
            this.Log(LogLevel.Info, "Version request received");
            SendMessage(command, Encoding.UTF8.GetBytes(firmwareVersion));
        }

        private void SendMessage(byte command, byte[] payload)
        {
            if(payload.Length > byte.MaxValue)
            {
                this.Log(LogLevel.Warning, "Cannot send Syslink response: payload is too large.");
                return;
            }
            syslinkTxQueue.Enqueue(WrapSyslink(command, payload));
        }
        // {
        //     if(payload.Length > byte.MaxValue)
        //     {
        //         this.Log(LogLevel.Warning, "Cannot send Syslink response: payload is too large.");
        //         return;
        //     }
        //     SendRawMessage(WrapSyslink(command, payload));
        // }

        // Runs on the managed thread, once per millisecond of virtual time.
        private void WriteSyslink()
        {
            if(udpSocket != null)
            {
                PollRadio();
            }

            while(syslinkTxQueue.TryDequeue(out var frame))
            {
                for(int i = 0; i < frame.Length; ++i)
                {
                    CharReceived?.Invoke(frame[i]);
                }
            }
        }

        private void PollRadio()
        {
            if(!RadioReady)
            {
                // The STM32 has not initialised its radio link yet (no RADIO_READY): like a real radio with
                // nobody listening, the packets are lost. The client is expected to retry.
                while(udpRxQueue.TryDequeue(out _)) { }
                idleTicks = 0;
                return;
            }

            if(radioActivity)
            {
                // Set by the STM32 side when it sent a real packet (see TransmitRadioPacket).
                radioActivity = false;
                fastPollsRemaining = FastPollCount;
            }

            if(udpRxQueue.TryDequeue(out var packet))
            {
                idleTicks = 0;
                fastPollsRemaining = FastPollCount;
                SendMessage((byte)PacketType.RadioRaw, packet);
                return;
            }

            if(fastPollsRemaining > 0)
            {
                fastPollsRemaining--;
            }
            else if(++idleTicks < NullPacketPeriodMs * TickFrequencyHz / 1000)
            {
                return;
            }

            idleTicks = 0;
            SendMessage((byte)PacketType.RadioRaw, nullRadioPacket);
        }

        // Creates a complete Syslink message, including header and checksums.
        public static byte[] WrapSyslink(byte command, byte[] payload)
        {
            byte[] result = new byte[payload.Length + 6];
            result[0] = 0xBC;
            result[1] = 0xCF;
            result[2] = command;
            result[3] = (byte)payload.Length;
            Array.Copy(payload, 0, result, 4, payload.Length);
            byte[] checksum = ComputeCheckSum(result, (byte)payload.Length);
            result[payload.Length + 4] = checksum[0];
            result[payload.Length + 5] = checksum[1];
            return result;
        }

        private void UnwrapSyslink(byte[] packet, out byte packet_type, out byte payload_length, out byte[] payload, out byte[] checksum)
        {
            packet_type = packet[2];
            payload_length = packet[3];
            payload = new byte[payload_length];
            checksum = new byte[2];
            Array.Copy(packet, 4, payload, 0, payload_length);
            Array.Copy(packet, 4+payload_length, checksum, 0, 2);
            byte[] expectedChecksum = ComputeCheckSum(packet, payload_length);
            if(checksum[0] != expectedChecksum[0] || checksum[1] != expectedChecksum[1])
            {
                this.Log(LogLevel.Warning, "Invalid CheckSum.");
            }
        }

        private static byte[] ComputeCheckSum(byte[] packet, byte payload_length)
        {
            byte[] result = new byte[2];
            for(int i = 2; i <= payload_length + 3; i++)
            {
                result[0] += packet[i];     // Checksum 1
                result[1] += result[0];     // Checksum 2
            }
            return result;
        }

        private static int ReadUnsignedLittleEndian(byte[] data)
        {
            int value = 0;
            int count = Math.Min(data.Length, 4);
            for(int i = 0; i < count; ++i)
            {
                value |= data[i] << (8 * i);
            }
            return value;
        }

        private static void CopySingleLittleEndian(float value, byte[] destination, int offset)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            if(!BitConverter.IsLittleEndian)
            {
                Array.Reverse(bytes);
            }
            Array.Copy(bytes, 0, destination, offset, bytes.Length);
        }

        private void LogMalformedPayload(byte command)
        {
            this.Log(LogLevel.Warning, "Syslink packet 0x{0:X2} has an invalid or empty payload.", command);
        }

        public override void Reset()
        {
            base.Reset();
            receiveFifo.Clear();
            expectedPacketLength = -1;

            RadioChannel = 2400;
            RadioDataRate = "Unknown";
            RadioAddress = [0xE7, 0xE7, 0xE7, 0xE7, 0xE7];
            RadioTransmitPower = 0;
            RadioReady = false;
            BatteryAutoUpdate = false;
            LedOn = false;

            // Reset runs while the machine is paused, so the tick thread is not running.
            while(udpRxQueue.TryDequeue(out _)) { }
            while(syslinkTxQueue.TryDequeue(out _)) { }
            radioActivity = false;
            fastPollsRemaining = 0;
            idleTicks = 0;
            lock(udpPeerLock)
            {
                udpPeer = null;
            }
        }

        #region Radio link over UDP

        // Threading model:
        //  - A background thread blocks on the UDP socket and only does two things: answer the cflib scan probe,
        //    and push CRTP datagrams into a thread-safe queue.
        //  - A Renode managed thread (driven by virtual time) drains that queue on the emulation side and feeds
        //    the packets to the STM32 as Syslink RADIO_RAW frames. Since every byte sent to the UART is then
        //    emitted from the emulation thread, a radio frame can never be interleaved with a Syslink answer
        //    (battery, version, ...) in the middle of the byte stream.
        //  - STM32 -> client packets are sent directly from the emulation thread (UDP sendto does not block).
        //
        // Datagram format (same as the Simmyflie): [CRTP header byte][CRTP data, 0 to 30 bytes], nothing else.
        // A one-byte datagram 0xFF is cflib's scan probe: it is echoed back and never forwarded to the STM32.
        // The client is a single peer, learnt from the source address of the last CRTP datagram received.
        public void StartUdpRadioLink(string bindAddress, int port)
        {
            if(udpSocket != null)
            {
                throw new RecoverableException("The radio UDP link is already started.");
            }
            if(port < 1 || port > 65535)
            {
                throw new RecoverableException($"Invalid UDP port {port}.");
            }

            // Accepts an IP address or a host name ("localhost"); IPv4 is preferred for host names.
            if(!IPAddress.TryParse(bindAddress, out var address))
            {
                try
                {
                    address = Array.Find(Dns.GetHostAddresses(bindAddress), a => a.AddressFamily == AddressFamily.InterNetwork);
                }
                catch(SocketException)
                {
                    address = null;
                }
                if(address == null)
                {
                    throw new RecoverableException($"Cannot resolve UDP bind address '{bindAddress}'.");
                }
            }

            udpSocket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                udpSocket.Bind(new IPEndPoint(address, port));
            }
            catch(SocketException e)
            {
                udpSocket.Dispose();
                udpSocket = null;
                throw new RecoverableException($"Cannot bind the radio UDP socket to {address}:{port}: {e.Message}");
            }

            udpReceiveThread = new Thread(UdpReceiveLoop)
            {
                IsBackground = true,
                Name = "NRF51 radio UDP receive"
            };
            udpReceiveThread.Start();

            this.Log(LogLevel.Info, "Radio link listening on UDP {0}:{1}", address, port);
        }

        // Background thread: must not touch the UART or any emulated state.
        private void UdpReceiveLoop()
        {
            var buffer = new byte[2048];
            var anyAddress = udpSocket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;

            while(!udpDisposed)
            {
                int length;
                EndPoint source = new IPEndPoint(anyAddress, 0);
                try
                {
                    length = udpSocket.ReceiveFrom(buffer, ref source);
                }
                catch(SocketException e)
                {
                    if(udpDisposed)
                    {
                        break;
                    }
                    if(e.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // Windows reports an ICMP "port unreachable" (client gone) as an error on the next receive.
                        continue;
                    }
                    this.Log(LogLevel.Error, "Radio UDP receive failed: {0}", e.Message);
                    break;
                }
                catch(ObjectDisposedException)
                {
                    break;
                }

                if(length == 1 && buffer[0] == CrtpNullHeader)
                {
                    // Answered immediately, whatever the emulation speed, so that a scan never times out.
                    SendUdp(new[] { CrtpNullHeader }, (IPEndPoint)source);
                    continue;
                }

                if(length < 1 || length > MaxCrtpPacketSize)
                {
                    this.Log(LogLevel.Warning, "Dropping UDP datagram with invalid CRTP size ({0} bytes).", length);
                    continue;
                }

                if(udpRxQueue.Count >= MaxQueuedUdpPackets)
                {
                    this.Log(LogLevel.Warning, "Radio receive queue full, dropping UDP datagram.");
                    continue;
                }

                SetUdpPeer((IPEndPoint)source);
                var packet = new byte[length];
                Array.Copy(buffer, packet, length);
                udpRxQueue.Enqueue(packet);
                this.Log(LogLevel.Info, "UDP packet received: {0}", BitConverter.ToString(packet));
            }
        }

        // STM32 -> client. Called from the emulation thread.
        private void SendRadioPacketToUdp(byte[] packet)
        {
            if(udpSocket == null)
            {
                return;
            }

            IPEndPoint peer;
            lock(udpPeerLock)
            {
                peer = udpPeer;
            }

            if(peer == null)
            {
                this.Log(LogLevel.Debug, "No radio client connected, dropping packet from the STM32.");
                return;
            }
            SendUdp(packet, peer);
            this.Log(LogLevel.Info, "UDP packet sent: {0}", BitConverter.ToString(packet));
        }

        private void SendUdp(byte[] data, IPEndPoint destination)
        {
            try
            {
                udpSocket.SendTo(data, destination);
            }
            catch(SocketException e)
            {
                this.Log(LogLevel.Warning, "Radio UDP send to {0} failed: {1}", destination, e.Message);
            }
            catch(ObjectDisposedException)
            {
                // The peripheral is being disposed.
            }
        }

        private void SetUdpPeer(IPEndPoint endpoint)
        {
            lock(udpPeerLock)
            {
                if(udpPeer == null || !udpPeer.Equals(endpoint))
                {
                    udpPeer = endpoint;
                    this.Log(LogLevel.Info, "Radio client is now {0}", endpoint);
                }
            }
        }

        public void Dispose()
        {
            udpDisposed = true;
            syslinkWriteThread?.Stop();
            udpSocket?.Close();
        }

        #endregion

        private enum PacketType : byte
        {
            RadioRaw              = 0x00,
            RadioChannel          = 0x01,
            RadioDataRate         = 0x02,
            RadioAddress          = 0x05,
            RadioPower            = 0x07,
            RadioReady            = 0x0B,

            PmBatteryState        = 0x13,
            PmBatteryAutoupdate   = 0x14,
            PmShutdownRequest     = 0x15,
            PmShutdownAck         = 0x16,
            PmLedOn               = 0x17,
            PmLedOff              = 0x18,

            OwScan                = 0x20,
            OwRead                = 0x22,

            SysNrfVersion         = 0x30
        }
        private readonly Dictionary<PacketType, Action<byte, byte[]>> packetHandlers;

        public int RadioChannel { get; private set; } = 2400;
        public string RadioDataRate { get; private set; } = "Unknown";
        public byte[] RadioAddress { get; private set; } = [0xE7, 0xE7, 0xE7, 0xE7, 0xE7];
        public sbyte RadioTransmitPower { get; private set; } = 0;
        public bool RadioReady { get; private set; } = false;

        public bool BatteryAutoUpdate { get; private set; } = false;
        public bool LedOn { get; private set; } = false;

        public event Action<byte[]> RadioPacketReceived;

        // Period of the null packets (STM32 flow-control credits) when the radio link is idle.
        // Can be changed from the monitor:  sysbus.nrf NullPacketPeriodMs 5
        public int NullPacketPeriodMs
        {
            get => nullPacketPeriodMs;
            set
            {
                if(value < 1)
                {
                    throw new RecoverableException("NullPacketPeriodMs must be at least 1.");
                }
                nullPacketPeriodMs = value;
            }
        }

        public uint BaudRate { get; }
        public Bits StopBits { get; }
        public Parity ParityBit { get; }
        public event Action<byte> CharReceived;

        private readonly string firmwareVersion;
        private readonly byte deckCount;
        private readonly byte[] deckData;
        private readonly float batteryVoltage;
        private readonly float batteryChargeCurrent;
        private readonly Machine udpMachine;
        private readonly Queue<byte> receiveFifo = new();
        private int expectedPacketLength = -1;

        private const byte CrtpNullHeader = 0xFF;
        private const int MaxCrtpPacketSize = 31;       // header + 30 data bytes
        private const int MaxQueuedUdpPackets = 256;
        private const int TickFrequencyHz = 1000;      // virtual time
        private const int FastPollCount = 10;

        private readonly ConcurrentQueue<byte[]> udpRxQueue = new();
        private readonly object udpPeerLock = new();
        private IPEndPoint udpPeer;
        private volatile Socket udpSocket;
        private Thread udpReceiveThread;
        private readonly IManagedThread syslinkWriteThread;
        private readonly ConcurrentQueue<byte[]> syslinkTxQueue = new();
        private volatile bool udpDisposed;

        private static readonly byte[] nullRadioPacket = [CrtpNullHeader];
        // Used by the tick thread only...
        private int fastPollsRemaining;
        private int idleTicks;
        // ...except this flag, set by the emulation thread and consumed by the tick thread.
        private volatile bool radioActivity;
        private volatile int nullPacketPeriodMs = 10;
    }
}
