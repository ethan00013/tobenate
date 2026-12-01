import socket,struct,sys
def rcon(cmd,port=25576,pw="<redacted>"):
    s=socket.create_connection(("127.0.0.1",port),timeout=10)
    def send(i,t,b):
        p=struct.pack("<ii",i,t)+b.encode()+b"\0\0"
        s.sendall(struct.pack("<i",len(p))+p)
    def recv():
        n=struct.unpack("<i",s.recv(4))[0]; d=b""
        while len(d)<n: d+=s.recv(n-len(d))
        return struct.unpack("<ii",d[:8])+(d[8:-2].decode(errors="replace"),)
    send(1,3,pw); recv()
    send(2,2,cmd); r=recv(); s.close(); return r[2]
if __name__=="__main__": print(rcon(" ".join(sys.argv[1:])))
