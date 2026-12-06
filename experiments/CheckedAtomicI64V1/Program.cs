using System;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using AttoAtomicExperiment;

static class Program
{
    static void Require(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
    }
    static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("expected " + typeof(T).Name);
    }
    static void Matrix()
    {
        string[] valid = { "10000", "11000", "10000", "11000", "11001" };
        for (int s=-1;s<=5;s++) for(int f=-1;f<=5;f++)
        {
            var c=new CheckedAtomicI64Cell(42);
            bool allow=s>=0&&s<5&&f>=0&&f<5&&valid[s][f]=='1';
            if(allow)
            {
                Require(c.Compare(41,99,s,f)==new CheckedAtomicI64Cell.CompareExchange(false,42),"failed CAS receipt");
                Require(c.Load()==42,"failed CAS published");
                Require(c.Compare(42,7,s,f)==new CheckedAtomicI64Cell.CompareExchange(true,42),"successful CAS receipt");
                Require(c.Load()==7,"CAS result");
            }
            else
            {
                Reject<ArgumentOutOfRangeException>(()=>c.Compare(42,7,s,f));
                Require(c.Load()==42,"invalid CAS published");
            }
        }
        Console.WriteLine("PASS 49 CAS order pairs");
    }
    static void Scalar()
    {
        for(int o=-1;o<=5;o++)
        {
            var c=new CheckedAtomicI64Cell(6);
            if(o is 0 or 1 or 4)Require(c.Load(o)==6,"load");else Reject<ArgumentOutOfRangeException>(()=>c.Load(o));
            if(o is 0 or 2 or 4)c.Store(7,o);else Reject<ArgumentOutOfRangeException>(()=>c.Store(7,o));
            Require(c.Load()==(o is 0 or 2 or 4?7:6),"store admission");
            c.Store(6);
            if(o>=0&&o<=4)
            {
                Require(c.FetchAnd(3,o)==6&&c.Load()==2,"and");
                Require(c.FetchOr(4,o)==2&&c.Load()==6,"or");
                Require(c.FetchXor(3,o)==6&&c.Load()==5,"xor");
                Require(c.Swap(0,o)==5&&c.Load()==0,"swap");
                Reject<OverflowException>(()=>c.FetchSub(long.MinValue,o));Require(c.Load()==0,"zero minus min");
                c.Store(long.MinValue);Require(c.FetchSub(long.MinValue,o)==long.MinValue&&c.Load()==0,"min minus min");
                c.Store(long.MaxValue);Reject<OverflowException>(()=>c.FetchAdd(1,o));Require(c.Load()==long.MaxValue,"upper boundary");
                c.Store(long.MinValue);Reject<OverflowException>(()=>c.FetchSub(1,o));Require(c.Load()==long.MinValue,"lower boundary");
            }
            else
            {
                foreach(var op in new Action[]{()=>c.FetchAdd(3,o),()=>c.FetchSub(3,o),()=>c.FetchAnd(3,o),()=>c.FetchOr(3,o),()=>c.FetchXor(3,o),()=>c.Swap(3,o)})
                {Reject<ArgumentOutOfRangeException>(op);Require(c.Load()==6,"invalid RMW published");}
            }
        }
    }
    static void Wide()
    {
        long[] values={long.MinValue,long.MinValue+1,long.MinValue/2,-2,-1,0,1,2,long.MaxValue/2,long.MaxValue-1,long.MaxValue};
        int cases=0;
        foreach(long a in values) foreach(long b in values) for(int o=-1;o<=5;o++) foreach(bool sub in new[]{false,true})
        {
            var c=new CheckedAtomicI64Cell(a);
            System.Numerics.BigInteger z=sub?(System.Numerics.BigInteger)a-b:(System.Numerics.BigInteger)a+b;
            bool invalid=o<0||o>4,overflow=z<long.MinValue||z>long.MaxValue;
            long Call()=>sub?c.FetchSub(b,o):c.FetchAdd(b,o);
            if(invalid)Reject<ArgumentOutOfRangeException>(()=>Call());
            else if(overflow)Reject<OverflowException>(()=>Call());
            else Require(Call()==a,"wide receipt");
            Require(c.Load()==(invalid||overflow?a:(long)z),"wide final state");
            cases++;
        }
        Require(cases==1694,"wide census");
        Console.WriteLine($"NET_ATOMIC_WIDE_PASS cases={cases}");
    }
    static void Race(bool add)
    {
        const int cap=4096,n=4,attempts=2048;
        long start=add?long.MaxValue-cap:long.MinValue+cap,limit=add?long.MaxValue:long.MinValue;
        var c=new CheckedAtomicI64Cell(start);
        using var ready=new CountdownEvent(n);
        using var go=new ManualResetEventSlim(false);
        var threads=new Thread[n];var receipts=new List<long>[n];var overflows=new int[n];var errors=new Exception?[n];
        for(int i=0;i<n;i++)
        {
            int id=i;receipts[id]=new List<long>();
            threads[id]=new Thread(()=>{
                try
                {
                    ready.Signal();
                    Require(go.Wait(TimeSpan.FromSeconds(10)),"start deadline");
                    for(int j=0;j<attempts;j++)
                    {
                        try {receipts[id].Add(add?c.FetchAdd(1,(id+j)%5):c.FetchSub(1,(id+j)%5));}
                        catch(OverflowException){Require(c.Load()==limit,"overflow before boundary");overflows[id]++;}
                    }
                }
                catch(Exception e){errors[id]=e;}
            }){IsBackground=true};
            threads[id].Start();
        }
        bool started=ready.Wait(TimeSpan.FromSeconds(10));go.Set();Require(started,"ready deadline");
        foreach(var t in threads)Require(t.Join(TimeSpan.FromSeconds(20)),"join deadline");
        foreach(var e in errors)if(e!=null)throw e;
        var values=receipts.SelectMany(x=>x).OrderBy(x=>x).ToArray();
        Require(values.Length==cap&&overflows.Sum()==n*attempts-cap&&c.Load()==limit,"conservation");
        for(int i=0;i<cap;i++)Require(values[i]==(add?start+i:limit+1+i),"duplicate/missing old value");
        Console.WriteLine($"PASS {(add?"add":"sub")}: {cap} unique successes, {overflows.Sum()} rejected overflows");
    }
    static void Publication(int publish,int observe,string label)
    {
        const int rounds=4096;
        var data=new CheckedAtomicI64Cell(0);var ready=new CheckedAtomicI64Cell(0);var ack=new CheckedAtomicI64Cell(0);
        var watch=System.Diagnostics.Stopwatch.StartNew();
        void Await(CheckedAtomicI64Cell c,long target)
        {
            while(true){long n=c.Load(observe);Require(n<=target,"sequence overshoot");if(n==target)return;
                Require(watch.Elapsed<TimeSpan.FromSeconds(15),"publication deadline");Thread.Yield();}
        }
        var errors=new Exception?[2];
        var producer=new Thread(()=>{try{for(int i=1;i<=rounds;i++){Await(ack,i-1);data.Store(-17L*i,0);ready.Store(i,publish);}}catch(Exception e){errors[0]=e;}}){IsBackground=true};
        var consumer=new Thread(()=>{try{for(int i=1;i<=rounds;i++){Await(ready,i);Require(data.Load(0)==-17L*i,"stale payload");ack.Store(i,publish);}}catch(Exception e){errors[1]=e;}}){IsBackground=true};
        producer.Start();consumer.Start();
        Require(producer.Join(TimeSpan.FromSeconds(20)),"producer join");Require(consumer.Join(TimeSpan.FromSeconds(20)),"consumer join");
        foreach(var e in errors)if(e!=null)throw e;
        Require(ack.Load()==rounds,"final ack");
        Console.WriteLine($"NET_PUBLICATION_PASS mode={label} rounds={rounds}");
    }
    public static void Main(){Matrix();Scalar();Wide();Race(true);Race(false);Publication(2,1,"release_acquire");Publication(4,4,"seq_cst");}
}
