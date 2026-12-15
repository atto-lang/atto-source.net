// Linux NativeAOT fixed-roster host voter reference; not Raft or guest code.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
internal static partial class DurableVoter
{
    [LibraryImport("libcrypto.so.3",StringMarshalling=StringMarshalling.Utf8)] private static partial nint EVP_PKEY_new_raw_private_key_ex(nint c,string n,nint p,byte[] k,nuint l);
    [LibraryImport("libcrypto.so.3",StringMarshalling=StringMarshalling.Utf8)] private static partial nint EVP_PKEY_new_raw_public_key_ex(nint c,string n,nint p,byte[] k,nuint l);
    [LibraryImport("libcrypto.so.3")] private static partial int EVP_PKEY_get_raw_public_key(nint k,[Out] byte[] b,ref nuint n);
    [LibraryImport("libcrypto.so.3")] private static partial void EVP_PKEY_free(nint k);
    [LibraryImport("libcrypto.so.3")] private static partial nint EVP_MD_CTX_new();
    [LibraryImport("libcrypto.so.3")] private static partial void EVP_MD_CTX_free(nint c);
    [LibraryImport("libcrypto.so.3")] private static partial int EVP_DigestSignInit(nint c,nint p,nint m,nint e,nint k);
    [LibraryImport("libcrypto.so.3")] private static partial int EVP_DigestSign(nint c,[Out] byte[] s,ref nuint n,byte[] m,nuint l);
    [LibraryImport("libcrypto.so.3")] private static partial int EVP_DigestVerifyInit(nint c,nint p,nint m,nint e,nint k);
    [LibraryImport("libcrypto.so.3")] private static partial int EVP_DigestVerify(nint c,byte[] s,nuint n,byte[] m,nuint l);
    [LibraryImport("libc",StringMarshalling=StringMarshalling.Utf8,SetLastError=true)] private static partial int open(string path,int flags);
    [LibraryImport("libc",SetLastError=true)] private static partial int fsync(int fd);
    [LibraryImport("libc")] private static partial int close(int fd);
    private static byte[] Fill(int n,byte v)=>Enumerable.Repeat(v,n).ToArray();
    private static byte[] U64(ulong v){byte[] a=new byte[8];BinaryPrimitives.WriteUInt64BigEndian(a,v);return a;}
    private static void Need(bool ok){if(!ok)throw new InvalidOperationException("durable voter");}
    private static readonly byte[] Domain=Fill(16,7);
    private static byte[] Pub(byte i){
        nint k=EVP_PKEY_new_raw_private_key_ex(0,"ED25519",0,Fill(32,i),32);Need(k!=0);
        try{byte[] p=new byte[32];nuint n=32;Need(EVP_PKEY_get_raw_public_key(k,p,ref n)==1&&n==32);return p;}finally{EVP_PKEY_free(k);}
    }
    private static readonly byte[][] Keys=Enumerable.Range(1,5).Select(i=>Pub((byte)i)).ToArray();
    private static readonly byte[] Roster=SHA256.HashData([..Encoding.ASCII.GetBytes("atto-reference-roster-v1"),..Domain,5,..Enumerable.Range(1,5).SelectMany(i=>Fill(16,(byte)i).Concat(Keys[i-1]))]);
    private sealed record Vote(byte Id,ulong Ballot,ulong Prior,byte[] Value,byte[] Sig);
    private sealed record State(ulong Promise,ulong Accepted,byte[] Value);
    private static byte[] Message(byte kind,Vote v)=>[
        ..Encoding.ASCII.GetBytes("atto-reference-vote-v1"),kind,..Domain,..Roster,..Fill(16,v.Id),..U64(v.Ballot),
        ..(kind==1?(v.Prior==0?new byte[]{0}:new byte[]{1}.Concat(U64(v.Prior)).Concat(v.Value).ToArray()):v.Value)];
    private static Vote Sign(byte kind,Vote v){
        nint k=EVP_PKEY_new_raw_private_key_ex(0,"ED25519",0,Fill(32,v.Id),32),c=0;
        try{Need(k!=0);c=EVP_MD_CTX_new();Need(c!=0&&EVP_DigestSignInit(c,0,0,0,k)==1);
            byte[] m=Message(kind,v),s=new byte[64];nuint n=64;Need(EVP_DigestSign(c,s,ref n,m,(nuint)m.Length)==1&&n==64);return v with{Sig=s};
        }finally{if(c!=0)EVP_MD_CTX_free(c);if(k!=0)EVP_PKEY_free(k);}
    }
    private static bool Verify(byte kind,Vote v){
        if(v.Id<1||v.Id>5||v.Sig.Length!=64||v.Value.Length!=32)return false;
        nint k=EVP_PKEY_new_raw_public_key_ex(0,"ED25519",0,Keys[v.Id-1],32),c=0;
        try{if(k==0)return false;c=EVP_MD_CTX_new();byte[] m=Message(kind,v);return c!=0&&EVP_DigestVerifyInit(c,0,0,0,k)==1&&EVP_DigestVerify(c,v.Sig,64,m,(nuint)m.Length)==1;}
        finally{if(c!=0)EVP_MD_CTX_free(c);if(k!=0)EVP_PKEY_free(k);}
    }
    private static byte[]? Choose(ulong ballot,Vote[] proof,byte[] fallback){
        if(ballot==0||proof.Length<3||proof.Length>5||fallback.Length!=32)return null;
        var seen=new HashSet<byte>();var priors=new Dictionary<ulong,byte[]>();ulong high=0;byte[] selected=fallback;
        foreach(var v in proof){
            if(v.Ballot!=ballot||v.Prior>ballot||!seen.Add(v.Id)||!Verify(1,v))return null;
            if(v.Prior==0)continue;
            if(priors.TryGetValue(v.Prior,out var old)&&!old.SequenceEqual(v.Value))return null;
            priors[v.Prior]=v.Value;if(v.Prior>high){high=v.Prior;selected=v.Value;}
        }return selected;
    }
    private static bool Certify(ulong b,byte[] v,Vote[] votes)=>b!=0&&votes.Length>=3&&votes.Length<=5&&votes.Select(x=>x.Id).Distinct().Count()==votes.Length&&votes.All(x=>x.Ballot==b&&x.Value.SequenceEqual(v)&&Verify(2,x));
    // Sequential fixture: no concurrent handle, external rollback or untrusted directory support.
    private sealed class Voter(string dir,byte id){
        private string PathName=>Path.Combine(dir,"state");
        private byte[] Identity=>[..Domain,..Roster,..Fill(16,id)];
        private State Read(){
            using var f=new FileStream(PathName,FileMode.Open,FileAccess.Read,FileShare.Read);
            Need(f.Length==112);byte[] b=new byte[112];f.ReadExactly(b);
            Need(b.AsSpan(0,64).SequenceEqual(Identity));ulong p=BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(64)),a=BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(72));
            Need(a<=p&&(a!=0||b.AsSpan(80).SequenceEqual(new byte[32])));return new(p,a,b[80..]);
        }
        private void Persist(State s){
            string temp=Path.Combine(dir,Guid.NewGuid().ToString("N"));
            try{
                using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){f.Write([..Identity,..U64(s.Promise),..U64(s.Accepted),..s.Value]);f.Flush(true);}
                File.Move(temp,PathName,true);
                int fd=open(dir,0);Need(fd>=0);try{Need(fsync(fd)==0);}finally{close(fd);}
                var r=Read();Need(r.Promise==s.Promise&&r.Accepted==s.Accepted&&r.Value.SequenceEqual(s.Value));
            }finally{File.Delete(temp);}
        }
        internal void Init(){Need(!Directory.Exists(dir));Directory.CreateDirectory(dir);Persist(new(0,0,new byte[32]));}
        internal Vote? Prepare(ulong b){var s=Read();if(b==0||b<s.Promise)return null;Persist(s with{Promise=b});return Sign(1,new(id,b,s.Accepted,s.Value,[]));}
        internal Vote? Accept(ulong b,byte[] v,Vote[] proof){
            var selected=Choose(b,proof,v);if(selected==null||!selected.SequenceEqual(v))return null;
            var s=Read();if(b!=s.Promise||s.Accepted==b&&!s.Value.SequenceEqual(v))return null;
            Persist(new(b,b,v));return Sign(2,new(id,b,0,v,[]));
        }
    }
    internal static void Run(){
        string root=Path.Combine(Path.GetTempPath(),"atto-voters-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try{
            Voter V(int i)=>new(Path.Combine(root,"v"+i),(byte)i);
            for(int i=1;i<=5;i++)V(i).Init();
            byte[] a=Fill(32,8),b=Fill(32,9);
            Vote[] first=Enumerable.Range(1,3).Select(i=>V(i).Prepare(1)!).ToArray();
            Need(V(1).Accept(1,a,first[..2])==null);
            Vote[] old=Enumerable.Range(1,3).Select(i=>V(i).Accept(1,a,first)!).ToArray();
            Need(Certify(1,a,old)&&!Certify(1,a,old[..2]));Need(V(1).Accept(1,b,first)==null);
            Vote[] next=Enumerable.Range(3,3).Select(i=>V(i).Prepare(ulong.MaxValue)!).ToArray();
            Need(Choose(ulong.MaxValue,next,b)!.SequenceEqual(a));Need(V(3).Prepare(1)==null);Need(V(4).Accept(ulong.MaxValue,b,next)==null);
            var bad=(Vote[])next.Clone();byte[] sig=(byte[])bad[0].Sig.Clone();sig[0]^=1;bad[0]=bad[0] with{Sig=sig};Need(V(4).Accept(ulong.MaxValue,a,bad)==null);
            Vote[] final=Enumerable.Range(3,3).Select(i=>V(i).Accept(ulong.MaxValue,a,next)!).ToArray();
            Need(Certify(ulong.MaxValue,a,final)&&!Certify(ulong.MaxValue,b,final));Need(V(3).Accept(ulong.MaxValue,a,next)!=null);
            Console.WriteLine("NET_DURABLE_VOTER_PASS voters=5 quorum=3 takeover=1 guest_atto=0");
        }finally{Directory.Delete(root,true);}
    }
}
