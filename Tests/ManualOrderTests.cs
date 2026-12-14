using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace ClipJoin.Tests;

public class ManualOrderTests
{
    [Theory]
    [InlineData("bcd", false, "bcdae")]
    [InlineData("bcd", true, "aebcd")]
    [InlineData("bd", false, "badce")]
    [InlineData("bd", true, "acbed")]
    [InlineData("abd", false, "abdce")]
    [InlineData("bde", true, "acbde")]
    [InlineData("abcde", true, "abcde")]
    [InlineData("", false, "abcde")]
    public void MoveOne_MovesEachRunWithoutCyclingAtEnds(string chosen, bool down, string expected)
    {
        var files = new ObservableCollection<char>("abcde");
        files.CollectionChanged += (_, e) => Assert.Equal(NotifyCollectionChangedAction.Move, e.Action);
        ManualOrder.MoveOne(files, chosen.ToHashSet(), down);
        Assert.Equal(expected, new string(files.ToArray()));
    }

    [Fact]
    public void MoveTo_PreservesBothRelativeOrdersAtEveryInsertionPoint()
    {
        // Include discontiguous selections straddling the drop point, and both end buttons.
        var original = Enumerable.Range(0, 6).ToArray();
        for (int mask = 0; mask < 1 << original.Length; mask++)
        {
            var selected = original.Where(i => (mask & (1 << i)) != 0).Reverse().ToHashSet();
            for (int gap = 0; gap <= original.Length; gap++)
            {
                var files = new ObservableCollection<int>(original);
                var expected = original.Take(gap).Except(selected)
                    .Concat(original.Where(selected.Contains))
                    .Concat(original.Skip(gap).Except(selected));

                ManualOrder.MoveTo(files, selected, gap);
                Assert.Equal(expected, files);
            }
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void MoveTo_InvalidGapLeavesListUntouched(int gap)
    {
        var files = new ObservableCollection<char>("abc");
        Assert.Throws<ArgumentOutOfRangeException>(() => ManualOrder.MoveTo(files, "b".ToHashSet(), gap));
        Assert.Equal("abc", new string(files.ToArray()));
    }
}
