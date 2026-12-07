
import logging
import queue
import threading
import time
import socket

from nrf_model import NRF
from syslink_encapsulation import parse_syslink, build_syslink_frame


class TCPLink:
    def __init__(
        self, 
        host='localhost', 
        port=3457, 
    ):
        self.host = host
        self.port = port
        self._tcp = None
        self._read_callbacks = []
        self._write_queue = queue.Queue()
        self._write_thread = threading.Thread(target=self._write, daemon=True)
        self._read_thread = threading.Thread(target=self._read, daemon=True)
        self.stop_flag = threading.Event()
        logging.info(f'TCP {host}:{port} initialized')

    def _write(self):
        """Private method, runs in a dedicated thread"""
        connection_packet = build_syslink_frame(NRF.Radio.PacketTypes.RAW, b'\xFF')
        while not self.stop_flag.is_set():
            time.sleep(0.01)
            self._tcp.sendall(connection_packet)
            data = self._write_queue.get()
            if data is None:
                data = connection_packet
            self._tcp.sendall(data)

    def _read(self):
        """Private method, runs in a dedicated thread"""
        buf = b''
        while not self.stop_flag.is_set():
            try:
                chunk = self._tcp.recv(1024)
            except socket.timeout:
                continue
            buf += chunk
            frames, buf = parse_syslink(buf)
            if not frames:
                continue
            for callback in self._read_callbacks:
                callback(frames)

    def add_read_callback(self, callback_function: callable):
        """
        Adds a function to call when a packet is received from Renode
        callback signature:
        - input: frames List[Tuple[packet_type, payload]]: List of framed Syslink packets
        - output: None
        """
        self._read_callbacks.append(callback_function)

    def reset_read_callbacks(self):
        self._read_callbacks = []

    def start(self):
        logging.info('Starting TCP link')
        self.stop_flag.clear()
        self._tcp = socket.create_connection((self.host, self.port))
        self._tcp.settimeout(0.5)
        self._write_thread.start()
        self._read_thread.start()
        logging.info('TCP link started')

    def stop(self):
        logging.info('Stopping TCP link')
        self.stop_flag.set()
        self._write_thread.join(timeout=1)
        self._read_thread.join(timeout=1)
        self._tcp.close()
        logging.info('TCP link stopped')

    def write(self, data: bytes):
        """Send Syslink packet to Renode via TCP"""
        self._write_queue.put(data)
