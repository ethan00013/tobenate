import re,sys,os
base=sys.argv[1]; out=sys.argv[2]
p=base+"/net/minecraft/network/protocol/"
files=[("handshake","handshake/HandshakeProtocols.java"),("login","login/LoginProtocols.java"),("configuration","configuration/ConfigurationProtocols.java"),("play","game/GameProtocols.java")]
res=[]
for state,f in files:
    t=open(p+f,encoding="utf8").read()
    for flow in ("SERVERBOUND","CLIENTBOUND"):
        m=re.search(r"public static final \w+<[^;]*?> %s_TEMPLATE = (.*?)\n   \);"%flow,t,re.S)
        if not m: continue
        body=m.group(1)
        entries=re.findall(r"\.(addPacket|withBundlePacket)\(\s*(?:\n\s*)?(\w+)\.(\w+),\s*([\w.]+)",body)
        # first builder call might be 'builder -> builder.addPacket(' (matched via .addPacket)
        for i,(kind,cls,const,codec) in enumerate(entries):
            res.append((state,flow.lower(),i,const,codec.replace(".STREAM_CODEC","").replace("::new","")))
with open(out,"w") as o:
    o.write("# Packet ids for Minecraft 26.3 (protocol 777) - generated from decompiled registries\n\n")
    cur=None
    for s,fl,i,c,k in res:
        if (s,fl)!=cur:
            cur=(s,fl); o.write("\n## %s %s\n"%(s,fl))
        o.write("0x%02X  %-45s %s\n"%(i,c,k))
