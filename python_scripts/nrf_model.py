
import logging
import numpy
import struct
from enum import IntEnum


class NRFModule: 
    """
    Base class for all modules of the nRF chip
    A module handles a packet group (0x00 -> Radio, 0x10 -> Power management, 0x20 -> One-Wire..., see Syslink protocol documentation)
    Modules are in charge of multiple packet types and model the reaction and response of the nRF chip.
    For each packet type, a specific behaviour is expected, so each packet type must have its own method.
    
    packet_reaction is a dictionary that allows to redirect each packet type to its specific method in the module
    {
        packet_type (int) : method (Callable)
    }
    All inheriting class instances must populate the packet_reaction attribute with their own packet_type-method pairs
    """

    packet_reaction: dict = dict()

    def read(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
        """
        Entry point for packets
        In each module, the read() method redirects every packet type to the specific method in charge of its logic within the module.
        The input is a tuple that represents the "useful" part of a Syslink packet.
        - frame[0]: 1 byte that contains the packet type
        - frame[1]: payload of the packet (no length byte, no checksum)
        The output (out0, out1) is a tuple of bytes to send as a response.
        - out0 is sent back to the STM32 after re-encapsulation as a Syslink packet
        - out1 is sent to cflib as a CRTP packet

        Packet-type specific methods must have the same signature as read() and be added to the packet_reaction dict
        """
        type_ = frame[0]
        return self.packet_reaction.get(int.from_bytes(type_), self.unhandled_packet_type)(frame)

    def unhandled_packet_type(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
        """
        Default redirect method, when no specific method is found for the given packet type
        """
        logging.warning(f"Unhandled radio packet type: {frame[0].hex(' ')}")
        return None, None


class NRF:
    """
    This class models the behaviour of the nRF chip
    """
    class Radio(NRFModule): 
        _datarates = {0: "250kbps", 1: "1Mbps", 2: "2Mbps"}

        class PacketTypes(IntEnum):
            RAW = 0x00
            CHANNEL = 0x01
            DATARATE = 0x02
            ADDRESS = 0x05
            POWER = 0x07
            READY = 0x0B

        def __init__(self, channel: int = 2400, datarate: str = "Unknown"):
            self.channel = channel
            self.datarate = datarate
            self.address = b'\xE7\xE7\xE7\xE7\xE7'
            self.transmit_power: int = 0  # int8 in dBm
            self.ready: bool = False
            self.packet_reaction = {
                self.PacketTypes.RAW: self.transmit_radio_packet,
                self.PacketTypes.CHANNEL: self.set_channel,
                self.PacketTypes.DATARATE: self.set_datarate,
                self.PacketTypes.ADDRESS: self.set_address,
                self.PacketTypes.POWER: self.set_power,
                self.PacketTypes.READY: self.set_ready,
            }

        def transmit_radio_packet(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            type_, payload = frame
            return None, payload

        def set_channel(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            value = int.from_bytes(frame[1])
            self.channel = 2400 + value
            logging.info(f"Radio channel set to {self.channel} MHz")
            return frame[0] + frame[1], None

        def set_datarate(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            value = int.from_bytes(frame[1])
            self.datarate = self._datarates.get(value, "Unknown")
            logging.info(f"Radio datarate set to {self.datarate}")
            return frame[0] + frame[1], None

        def set_address(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            self.address = frame[1]
            logging.info(f"Radio address set to {self.address.hex(" ")}")
            return frame[0] + frame[1], None

        def set_power(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            self.transmit_power = int.from_bytes(frame[1], signed=True)
            logging.info(f"Radio transmit power set to {self.transmit_power} dBm")
            return frame[0] + frame[1], None

        def set_ready(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            self.ready = True
            logging.info("Radio ready")
            return frame[0] + frame[1], None

    class PM(NRFModule): 
        class PacketTypes(IntEnum):
            BATTERY_STATE = 0x13
            BATTERY_AUTOUPDATE = 0x14
            SHUTDOWN_REQUEST = 0x15
            SHUTDOWN_ACK = 0x16
            LED_ON = 0x17
            LED_OFF = 0x18

        def __init__(self):
            self.battery_voltage = 0
            self.battery_state = "Unknown"
            self.battery_autoupdate = False
            self.led_on = False

            self.packet_reaction = {
                self.PacketTypes.BATTERY_AUTOUPDATE: self.set_battery_autoupdate,
                self.PacketTypes.SHUTDOWN_ACK: self.handle_shutdown_ack,
                self.PacketTypes.LED_ON: self.set_led_on,
                self.PacketTypes.LED_OFF: self.set_led_off
            }

        def set_battery_autoupdate(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            self.battery_autoupdate = bool(int.from_bytes(frame[1]))
            logging.info(f"Battery autoupdate started")
            flags = 0x00    # 1-byte 
            vbat = 3.65     # battery voltage (V), 4-bytes float
            iset = 0.0      # charge current (mA), 4-bytes float
            # temp = 0x00   # temperature, 4-bytes float, optionnal
            response = self.PacketTypes.BATTERY_STATE.to_bytes(1) + flags.to_bytes(1) + struct.pack('<f', vbat) + struct.pack('<f', iset) # + struct.pack('<f', temp)
            return response, None

        def handle_shutdown_ack(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            logging.info("Shutdown request acknowledged by STM32")
            return None, None

        def set_led_on(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            self.led_on = True
            logging.info("Power management LED turned on")
            return None, None

        def set_led_off(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            self.led_on = False
            logging.info("Power management LED turned off")
            return None, None

    class OneWire(NRFModule): 
        """
        The One-Wire logic is already implemented in Renode, see CF_Syslink.cs
        This class must remain dormant to avoid duplicated Syslink packets and conflicts with the nRF model from Renode 
        """
        class PacketTypes(IntEnum):
            pass

        def __init__(self):
            self.packet_reaction = {}

    class System(NRFModule): 
        class PacketTypes(IntEnum):
            SYS_NRF_VERSION = 0x30

        def __init__(self, firmware_version: str = "nRF-model"):
            self.firmware_version = firmware_version
            self.packet_reaction = {
                self.PacketTypes.SYS_NRF_VERSION: self.send_firmware_version
            }

        def send_firmware_version(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
            response = self.PacketTypes.SYS_NRF_VERSION.to_bytes(1) + self.firmware_version.encode('utf-8')
            return response, None


    def __init__(self, firmware_version = "nRF-model"):
        self.firmware_version = firmware_version
        self.radio = self.Radio()
        self.power_management = self.PM()
        self.one_wire = self.OneWire()
        self.system = self.System(firmware_version=firmware_version)
        self.syslink_packet_groups = [0x0F, 0x1F, 0x2F, 0x3F]
        self.syslink_packet_group_allocation = [self.radio, self.power_management, self.one_wire, self.system]

    def read(self, frame: tuple[bytes, bytes]) -> tuple[bytes | None, bytes | None]:
        """
        Forwards the packet to the appropriate module depending on the packet type and returns the module response.
        """
        type_ = frame[0]
        group_number = numpy.searchsorted(self.syslink_packet_groups, int.from_bytes(type_))
        module = self.syslink_packet_group_allocation[group_number]
        response, radio_packet = module.read(frame)
        return response, radio_packet
