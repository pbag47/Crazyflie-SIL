

import time
import threading
import cflib
import cflib.crtp
import logging
from cflib.crazyflie import Crazyflie

from bridge import Bridge


logging.basicConfig(
    format='%(asctime)s.%(msecs)03d %(message)s', 
    level=logging.INFO,
    handlers=[
        logging.FileHandler(filename="logs/cflib.log", mode="w", encoding="utf-8"),
        logging.StreamHandler()
    ]
)

CF_CONNECTED = threading.Event()


def connected(link_uri):
    global CF_CONNECTED
    logging.info(f'Connected to {link_uri}')
    cf.commander.send_setpoint(0, 0, 0, 0) 
    CF_CONNECTED.set()
    

def disconnected(link_uri):
    global CF_CONNECTED
    CF_CONNECTED.clear()
    cf.commander.send_setpoint(0, 0, 0, 0) 
    logging.info(f'Disconnected from {link_uri}')


if __name__ == '__main__':
    cflib.crtp.init_drivers()

    URI = 'udp://localhost:3458'

    cf = Crazyflie(rw_cache='./cache')
    cf.connected.add_callback(connected)
    cf.disconnected.add_callback(disconnected)
    cf.packet_received.add_callback(lambda packet: logging.info(f'cflib: Packet received: {packet}'))

    bridge = Bridge()
    bridge.start()
    time.sleep(2)
    cf.open_link(URI)
    try:
        if CF_CONNECTED.wait(timeout=5):
            cf.commander.send_setpoint(0, 0, 0, 0)
            for _ in range(300):
                cf.commander.send_setpoint(0, 0, 0, 10000)
                time.sleep(0.04)
    finally:
        cf.close_link()
        bridge.stop()
