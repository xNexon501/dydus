using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace Dydus.Engine.Tests;

public class ShownListTests
{
    private sealed record Item(string Key, int Made);

    private static List<Item> Items(string keys, int made) => [.. keys.Select(k => new Item(k.ToString(), made))];

    [Theory]
    [InlineData("abcd", "abcd", 0)]
    [InlineData("abcd", "aXbcdY", 2)]
    [InlineData("abcd", "bd", 2)]
    [InlineData("abcd", "aXcd", 2)]
    [InlineData("abcd", "", 4)]
    [InlineData("", "abc", 3)]
    [InlineData("abcd", "dabc", 2)]
    public void Update_TouchesOnlyWhatDiffers(string shown, string next, int changes)
    {
        var list = new ObservableCollection<Item>(Items(shown, made: 1));
        var actions = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => actions.Add(e.Action);

        ShownList.Update(list, Items(next, made: 2), i => i.Key);

        Assert.Equal(next, string.Concat(list.Select(i => i.Key)));
        Assert.Equal(changes, actions.Count);
        Assert.All(list, i => Assert.Equal(shown.Contains(i.Key, StringComparison.Ordinal) ? 1 : 2, i.Made));
        Assert.All(actions, a => Assert.True(a is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove));
    }

    [Fact]
    public void Update_AnyListIntoAnyOther_AlsoWithTheSameKeyTwice()
    {
        var random = new Random(7);
        string Keys() => string.Concat(Enumerable.Range(0, random.Next(9)).Select(_ => (char)('a' + random.Next(6))));
        for (int i = 0; i < 5000; i++)
        {
            string next = Keys();
            var list = new ObservableCollection<Item>(Items(Keys(), made: 1));
            ShownList.Update(list, Items(next, made: 2), k => k.Key);
            Assert.Equal(next, string.Concat(list.Select(k => k.Key)));
        }
    }
}
