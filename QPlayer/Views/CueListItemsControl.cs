using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace QPlayer.Views;

internal class CueListItemsControl : ItemsControl
{
    private const int MAX_RECYCLED_CONTAINERS = 32;
    private readonly Queue<DependencyObject> recycledContainers = [];

    protected override AutomationPeer OnCreateAutomationPeer() => new CueListItemsControlAutomationPeer(this);

    internal ScrollViewer ScrollHost => GetScrollHost(this);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ScrollHost")]
    private extern static ScrollViewer GetScrollHost(ItemsControl @this);

    /*static CueListItemsControl()
    {
        ItemsPanelProperty.OverrideMetadata(typeof(CueListItemsControl), new FrameworkPropertyMetadata(GetDefaultItemsPanelTemplate(), OnItemsPanelChanged));
    }

    private static void OnItemsPanelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((CueListItemsControl)d).OnItemsPanelChanged((ItemsPanelTemplate)e.OldValue, (ItemsPanelTemplate)e.NewValue);
    }

    private static ItemsPanelTemplate GetDefaultItemsPanelTemplate()
    {
        ItemsPanelTemplate itemsPanelTemplate = new(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        itemsPanelTemplate.Seal();
        return itemsPanelTemplate;
    }*/

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is ContentPresenter && recycledContainers.Count < MAX_RECYCLED_CONTAINERS)
            recycledContainers.Enqueue(element);

        base.ClearContainerForItemOverride(element, item);
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is ContentPresenter content)
        {
            /*if (content.ContentTemplate != ItemTemplate)
                content.ContentTemplate = ItemTemplate;
            content.ContentTemplateSelector = ItemTemplateSelector;
            content.ContentStringFormat = ItemStringFormat;*/
            if (content.Content != item)
                content.Content = item;
            return;
        }

        base.PrepareContainerForItemOverride(element, item);
    }

    protected override DependencyObject GetContainerForItemOverride()
    {
        if (recycledContainers.TryDequeue(out var container))
            return container;

        var presenter = new ContentPresenter
        {
            ContentTemplate = ItemTemplate,
            ContentTemplateSelector = ItemTemplateSelector,
            ContentStringFormat = ItemStringFormat
        };
        return presenter;
    }
}

internal class CueListItemsControlAutomationPeer : FrameworkElementAutomationPeer//, IItemContainerProvider
{
    public CueListItemsControlAutomationPeer(FrameworkElement owner) : base(owner)
    {

    }

    protected override string GetClassNameCore() => "CueListItemsControl";

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    public override object? GetPattern(PatternInterface patternInterface)
    {
        return patternInterface switch
        {
            //PatternInterface.ItemContainer => this,
            PatternInterface.Scroll => GetScrollProvider(),
            _ => base.GetPattern(patternInterface),
        };
    }

    private IScrollProvider? GetScrollProvider()
    {
        var panel = (CueListItemsControl)Owner;
        if (panel.ScrollHost is not ScrollViewer scroll)
            return null;

        AutomationPeer automationPeer = CreatePeerForElement(scroll);
        if (automationPeer is not IScrollProvider provider)
            return null;

        automationPeer.EventsSource = this;
        return provider;
    }

    //[UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ScrollHost")]
    //private static extern ScrollViewer GetScrollHost(ItemsControl control);

    protected override List<AutomationPeer> GetChildrenCore()
    {
        List<AutomationPeer> peers = [];
        var control = (CueListItemsControl)Owner;
        var count = control.Items.Count;
        var generator = control.ItemContainerGenerator;
        for (int i = 0; i < count; i++)
        {
            var container = generator.ContainerFromIndex(i); //control.Items[i];
            if (container == null)
                continue;
            if (container is not CueDataControl cdc)
            {
                if (VisualTreeHelper.GetChildrenCount(container) == 0)
                    continue;

                if (VisualTreeHelper.GetChild(container, 0) is not CueDataControl child)
                    continue;
                cdc = child;
            }

            if ((FromElement(cdc) ?? CreatePeerForElement(cdc)) is not AutomationPeer peer)
                continue;

            peers.Add(peer);
        }

        return peers;
    }

    /*public IRawElementProviderSimple? FindItemByProperty(IRawElementProviderSimple startAfter, int propertyId, object value)
    {
        if (startAfter == null)
            return null;

        var control = (CueListItemsControl)Owner;
        var items = control.Items;
        var count = items.Count;
        var generator = control.ItemContainerGenerator;

        var peer = PeerFromProvider(startAfter) as ItemAutomationPeer;
        if (peer?.Item is not object item)
            return null;

        int start = items.IndexOf(item);
        if (start == -1 || start >= count - 1)
            return null;

        if (propertyId == 0)
        {
            if (items[start] is not UIElement elem)
                return null;
            if ((FromElement(elem) ?? CreatePeerForElement(elem)) is AutomationPeer childPeer)
                return ProviderFromPeer(childPeer);
            return null;
        }

        object obj = null;
        for (int j = num; j < itemCollection.Count; j++)
        {
            ItemAutomationPeer itemAutomationPeer2 = FindOrCreateItemAutomationPeer(itemCollection[j]);
            if (itemAutomationPeer2 == null)
            {
                continue;
            }

            try
            {
                peer.getprop
                obj = GetSupportedPropertyValue(itemAutomationPeer2, propertyId);
            }
            catch (Exception ex)
            {
                if (ex is ElementNotAvailableException)
                {
                    continue;
                }
            }

            if (value == null || obj == null)
            {
                if (obj == null && value == null && itemCollection.IndexOf(itemCollection[j]) == j)
                {
                    return ProviderFromPeer(itemAutomationPeer2);
                }
            }
            else if (value.Equals(obj) && itemCollection.IndexOf(itemCollection[j]) == j)
            {
                return ProviderFromPeer(itemAutomationPeer2);
            }
        }
    }

        return null;
    }*/
}
