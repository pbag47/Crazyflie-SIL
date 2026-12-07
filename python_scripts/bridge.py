

import logging

from nrf_model import NRF
from syslink_encapsulation import build_syslink_frame
from tcp_link import TCPLink
from udp_link import UDPLink


class Bridge:
    def __init__(self, 
                 tcp_host='localhost', 
                 tcp_port=3457, 
                 udp_host='localhost', 
                 udp_port=3458,
                 client=None,
                 ):
        self.tcp_link = TCPLink(tcp_host, tcp_port)
        self.udp_link = UDPLink(udp_host, udp_port, client)
        self.tcp_link.add_read_callback(self.renode_to_cflib)
        self.udp_link.add_read_callback(self.cflib_to_renode)
        self.nrf_model = NRF(firmware_version="virtual-nRF ")
        logging.info(f'Bridge TCP {tcp_host}:{tcp_port} <-> UDP {udp_host}:{udp_port} initialized')

    def start(self):
        logging.info('Starting TCP <-> UDP bridge')
        self.tcp_link.start()
        self.udp_link.start()

    def stop(self):
        logging.info('Stopping TCP <-> UDP bridge')
        self.tcp_link.stop()
        self.udp_link.stop()

    def cflib_to_renode(self, data: bytes):
        """
        Callback triggered by the UDPLink._read() method 
        CRTP packets received from cflib via UDP driver are encapsulated as Syslink packets, then forwarded to Renode via TCP link
        """
        logging.info(f'cflib -> Renode : {data.hex(" ")}')
        f = build_syslink_frame(NRF.Radio.PacketTypes.RAW, data)
        self.tcp_link.write(f)

    def renode_to_cflib(self, frames):
        """
        Callback triggered by the TCPLink._read() method
        Syslink packets received from Renode via TCP link are forwarded to the nRF model
        The nRF model either: 
        - responds with a Syslink packet which is sent back to Renode via TCP link
        - responds with a CRTP packet which is sent to cflib via UDP driver
        """
        for frame in frames:
            response, radio_packet = self.nrf_model.read(frame)
            if response:
                f = build_syslink_frame(response[0], response[1:])
                self.tcp_link.write(f)
            if radio_packet:
                logging.info(f'Renode -> cflib : {radio_packet.hex(" ")}')
                self.udp_link.write(radio_packet)

