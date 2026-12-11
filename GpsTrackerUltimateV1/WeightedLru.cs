namespace GpsTrackerUltimateV1;

// UI-owned bounded cache. No locks or background mutations.
public sealed class WeightedLru<TKey,TValue>(long capacity) where TKey:notnull
{
    private readonly Dictionary<TKey,LinkedListNode<(TKey Key,TValue Value,long Weight)>> entries=new();
    private readonly LinkedList<(TKey Key,TValue Value,long Weight)> order=new();
    public long Weight {get;private set;}
    public int Count=>entries.Count;
    public bool TryGet(TKey key,out TValue value)
    {
        if(entries.TryGetValue(key,out var node)){order.Remove(node);order.AddFirst(node);value=node.Value.Value;return true;}
        value=default!;return false;
    }
    public void Put(TKey key,TValue value,long weight)
    {
        if(weight<0)throw new ArgumentOutOfRangeException(nameof(weight));
        if(entries.Remove(key,out var previous)){order.Remove(previous);Weight-=previous.Value.Weight;}
        if(weight>capacity)return;
        var node=order.AddFirst((key,value,weight));entries.Add(key,node);Weight+=weight;
        while(Weight>capacity&&order.Last is {} tail){entries.Remove(tail.Value.Key);Weight-=tail.Value.Weight;order.RemoveLast();}
    }
    public void Clear(){entries.Clear();order.Clear();Weight=0;}
}
