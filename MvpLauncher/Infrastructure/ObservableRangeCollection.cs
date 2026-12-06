using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MvpLauncher.Infrastructure
{
    /// <summary>
    /// An observable collection that can replace or append a batch of items while
    /// raising a single collection-changed notification. This keeps large mod
    /// lists from triggering a layout pass for every individual item.
    /// </summary>
    public sealed class ObservableRangeCollection<T> : ObservableCollection<T>
    {
        public void AddRange(IEnumerable<T> items)
        {
            if (items == null) return;

            CheckReentrancy();

            var added = false;
            foreach (var item in items)
            {
                Items.Add(item);
                added = true;
            }

            if (!added) return;

            NotifyReset();
        }

        public void ReplaceAll(IEnumerable<T> items)
        {
            if (items == null) return;

            CheckReentrancy();

            Items.Clear();
            foreach (var item in items)
                Items.Add(item);

            NotifyReset();
        }

        private void NotifyReset()
        {
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
