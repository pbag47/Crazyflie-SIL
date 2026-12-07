
import logging 


def cksum(buf: bytes) -> bytes:
    """Computes checksum"""
    a = b = 0
    for x in buf:
        a = (a + x) & 0xFF
        b = (b + a) & 0xFF
    return bytes([a, b])


def build_syslink_frame(type_: int, data: bytes) -> bytes:
    """
    type_: packet type (uint8), see Syslink documentation
    data: packet payload (bytes)
    Returns a Syslink packet: 0xBC 0xCF type length payload checksum
    """
    body = bytes([type_, len(data)]) + data
    return b'\xBC\xCF' + body + cksum(body)


def parse_syslink(buf: bytes) -> tuple[list[tuple[bytes, bytes]], bytes]:
    """
    From a buffer of bytes (arbitrary number of packets, potentially incomplete last packet)
    Returns packets as a list of frames (type, payload), and the unconsumed bytes from incomplete last packet
    """
    start_bytes = b'\xBC\xCF'
    n_start_bytes = len(start_bytes)
    n_type_bytes = 1
    n_length_bytes = 1
    n_checksum_bytes = 2
    out = []
    while True:
        i = buf.find(start_bytes)
        if i < 0:
            return out, buf
        if i > 0:
            logging.warning(f"Discarding {i} bytes before start bytes, desync?")
            buf = buf[i:]
        if len(buf) < 4:
            return out, buf
        
        packet_type = buf[n_start_bytes : n_start_bytes + n_type_bytes]
        n_data_bytes = buf[n_start_bytes + n_type_bytes : n_start_bytes + n_type_bytes + n_length_bytes][0]
        n_packet_bytes = n_start_bytes + n_type_bytes + n_length_bytes + n_data_bytes + n_checksum_bytes

        if len(buf) < n_packet_bytes:
            return out, buf

        packet_data = buf[n_start_bytes + n_type_bytes + n_length_bytes : n_start_bytes + n_type_bytes + n_length_bytes + n_data_bytes]
        packet_checksum = buf[n_start_bytes + n_type_bytes + n_length_bytes + n_data_bytes : n_packet_bytes]
        computed_checksum = cksum(buf[n_start_bytes : n_packet_bytes - n_checksum_bytes])
        if computed_checksum == packet_checksum: 
            out.append((packet_type, packet_data))
            buf = buf[n_packet_bytes:]
        else:
            logging.warning(f'Checksum invalid: expected {computed_checksum.hex(" ")}, got {packet_checksum.hex(" ")}')
            return out, buf[n_start_bytes:]  # skip start bytes and try to resync
