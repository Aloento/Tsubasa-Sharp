import socket, sys
host = sys.argv[1]; port = int(sys.argv[2])
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.bind((host, port))
print(f'udp-echo listening {host}:{port}', flush=True)
while True:
    data, addr = s.recvfrom(65535)
    s.sendto(data, addr)
    print(f'udp-echo {addr[0]}:{addr[1]} bytes={len(data)}', flush=True)

