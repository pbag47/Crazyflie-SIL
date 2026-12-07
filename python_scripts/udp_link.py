
import logging
import queue
import socket
import threading


class UDPLink:
    def __init__(
        self, 
        host='localhost', 
        port=3458,
        client=None,
    ):
        self.host = host
        self.port = port
        self.client = client
        self._udp = None
        self._write_queue = queue.Queue()
        self._read_callbacks = []
        self._write_thread = threading.Thread(target=self._write, daemon=True)
        self._read_thread = threading.Thread(target=self._read, daemon=True)
        self.stop_flag = threading.Event()
        logging.info(f'UDP {host}:{port} initialized')

    def _write(self):
        """Private method, runs in a dedicated thread"""
        while not self.stop_flag.is_set():
            data = self._write_queue.get()
            if data is None:
                continue
            if self.client is None: 
                logging.warning(f"{data} could not be sent: undefined client")
                continue
            self._udp.sendto(data, self.client)

    def _read(self):
        """Private method, runs in a dedicated thread"""
        while not self.stop_flag.is_set():
            try:
                data, self.client = self._udp.recvfrom(1024)
            except socket.timeout:
                continue
            for callback in self._read_callbacks:
                callback(data)

    def add_read_callback(self, callback_function):
        """
        Adds a function to call when a CRTP packet is received from cflib
        callback signature:
        - input: data (bytes): CRTP packet
        - output: None
        """
        self._read_callbacks.append(callback_function)

    def reset_read_callbacks(self):
        self._read_callbacks = []

    def start(self):
        logging.info('Starting UDP link')
        self.stop_flag.clear()
        self._udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._udp.bind((self.host, self.port))
        self._udp.settimeout(0.5)
        self._write_thread.start()
        self._read_thread.start()
        logging.info('UDP link started')

    def stop(self):
        logging.info('Stopping UDP link')
        self.stop_flag.set()
        self._write_thread.join(timeout=1)
        self._read_thread.join(timeout=1)
        self._udp.close()
        logging.info('UDP link stopped')

    def write(self, data: bytes):
        """
        Send CRTP packet to cflib via UDP driver 
        """
        self._write_queue.put(data)