using BestCrush.Domain.Models;

namespace BestCrush.Services;

internal static class PetFoodPurchasing
{
    internal static MarketPurchaseResult? Buy(IReadOnlyList<MarketPriceObservation> observations,int quantity)
    {
        if(quantity==0)return new(0,0,0,new Dictionary<int,int>());
        var quotes=observations.OrderByDescending(quote=>quote.Quantity).ToArray();
        if (quotes.Length==0) return null;
        long best=long.MaxValue;int total=0;Dictionary<int,int>? selected=null;
        // Canonical lot sizes divide one another. For each size an optimal count
        // is zero, floor(remaining/size), or ceil(remaining/size): at most 3^4 leaves.
        Walk(0,quantity,0,0,[]);
        return selected is null ? null : new(best,quantity,total,selected,
            quotes.Where(quote=>selected.ContainsKey(quote.Quantity)).ToArray());
        void Walk(int index,int needed,long cost,long bought,Dictionary<int,int> lots)
        {
            if (cost>best) return;
            if (needed<=0)
            {
                if (bought>int.MaxValue) return;
                if (cost<best || (cost==best && bought<total)) {best=cost;total=(int)bought;selected=lots.ToDictionary();}
                return;
            }
            if (index>=quotes.Length) return;
            var quote=quotes[index];
            int floor=needed/quote.Quantity;
            foreach (int count in new[]{0,floor,floor+(needed%quote.Quantity==0 ? 0 : 1)}.Distinct())
            {
                if (count>0) lots[quote.Quantity]=count;else lots.Remove(quote.Quantity);
                if (count>0 && quote.Price>(long.MaxValue-cost)/count) continue;
                long units=(long)count*quote.Quantity;
                Walk(index+1,(int)Math.Max(0,needed-units),cost+count*quote.Price,bought+units,lots);
            }
            lots.Remove(quote.Quantity);
        }
    }

}
