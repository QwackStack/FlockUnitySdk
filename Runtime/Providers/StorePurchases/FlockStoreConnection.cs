using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using UnityEngine.Purchasing;

namespace Flock.Providers
{
    // Unity IAP 5's StoreController, through its order API: an order is finished by itself, never by its product.
    internal sealed class FlockUnityIapConnection : IFlockStoreConnection
    {
        private readonly StoreController _store = UnityIAPServices.StoreController();
        // Paid orders not handed over yet: a fetch raises each of its orders on its own just before it lists the same order objects, and the list tells them from a dialog's answer.
        private readonly List<PendingOrder> _arrived = new List<PendingOrder>();
        private bool _handingOver;
        // The product being asked for while Unity IAP starts the purchase, which refuses one it does not know with a product of its own.
        private string _askedFor;

        // Makes Unity IAP 5 FlockStore's store library from the start of play: on a phone, FlockStore.ConnectAsync buys through it.
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        [UnityEngine.Scripting.Preserve]
        private static void BeTheStoreLibrary() => FlockStore.StoreLibrary = () => new FlockUnityIapConnection();

        public event Action<FlockStoreOrder> OrderPaid;
        public event Action<FlockStoreOrder> OrderDeferred;
        public event Action<FlockStoreFailure> OrderFailed;

        public FlockUnityIapConnection()
        {
            _store.OnPurchasePending += HandlePending;
            _store.OnPurchaseDeferred += HandleDeferred;
            _store.OnPurchaseFailed += HandleFailed;
            _store.OnPurchasesFetched += HandleFetched;
            _store.OnStoreConnected += HandleConnected;
            _store.OnStoreDisconnected += HandleDisconnected;
            _store.OnPurchasesFetchFailed += HandleFetchFailed;
        }

        public Task ConnectAsync() => _store.Connect();

        public async Task RegisterProductsAsync(IReadOnlyList<FlockStoreProduct> products, CancellationToken cancellationToken)
        {
            if (products.Count == 0)
                return;
            List<ProductDefinition> definitions = new List<ProductDefinition>(products.Count);
            foreach (FlockStoreProduct product in products)
                definitions.Add(new ProductDefinition(product.ProductId, product.Consumable ? ProductType.Consumable : ProductType.NonConsumable));

            TaskCompletionSource<bool> answered = new TaskCompletionSource<bool>();
            Action<List<Product>> found = list => answered.TrySetResult(true);
            Action<ProductFetchFailed> missing = failure =>
            {
                FlockClient.Instance.Logger.LogWarning($"The store could not find {failure.FailedFetchProducts.Count} of Flock's products: {failure.FailureReason}");
                answered.TrySetResult(false);
            };
            _store.OnProductsFetched += found;
            _store.OnProductsFetchFailed += missing;
            try
            {
                // The store retries a fetch it cannot make; the caller's token ends the wait.
                using (cancellationToken.Register(() => answered.TrySetCanceled()))
                {
                    _store.FetchProducts(definitions);
                    await answered.Task;
                }
            }
            finally
            {
                _store.OnProductsFetched -= found;
                _store.OnProductsFetchFailed -= missing;
            }
        }

        // The editor's fake store has neither extension, so there the token is not set.
        public void SetAccountToken(string accountToken)
        {
            if (Guid.TryParse(accountToken, out Guid appleToken))
                _store.AppleStoreExtendedService?.SetAppAccountToken(appleToken);
            _store.GooglePlayStoreExtendedService?.SetObfuscatedAccountId(accountToken);
        }

        public void Buy(string productId)
        {
            _askedFor = productId;
            try
            {
                _store.PurchaseProduct(productId);
            }
            finally
            {
                _askedFor = null;
            }
        }

        public void Finish(FlockStoreOrder order) => _store.ConfirmPurchase((PendingOrder)order.Handle);

        public void FetchUnfinishedPurchases() => _store.FetchPurchases();

        public FlockStorePrice PriceOf(string productId)
        {
            ProductMetadata metadata = _store.GetProductById(productId)?.metadata;
            if (metadata == null || string.IsNullOrEmpty(metadata.localizedPriceString))
                return null;
            return new FlockStorePrice(metadata.localizedPriceString, metadata.localizedPrice, metadata.isoCurrencyCode);
        }

        public async Task<IReadOnlyList<FlockStoreOrder>> FetchOwnedPurchasesAsync(CancellationToken cancellationToken)
        {
            // Apple hands restored purchases back only once asked; Google lists every owned purchase on any fetch, and a store with
            // no restore of its own (the editor's) answers that it has none: only Apple's answer can be a failure (a sign-in refused).
            TaskCompletionSource<string> restored = new TaskCompletionSource<string>();
            _store.RestoreTransactions((done, message) => restored.TrySetResult(done || _store.AppleStoreExtendedService == null ? null : message ?? "no reason given"));
            TaskCompletionSource<IReadOnlyList<FlockStoreOrder>> fetched = new TaskCompletionSource<IReadOnlyList<FlockStoreOrder>>();
            Action<Orders> listed = orders =>
            {
                List<FlockStoreOrder> owned = new List<FlockStoreOrder>();
                foreach (ConfirmedOrder order in orders.ConfirmedOrders)
                    owned.Add(new FlockStoreOrder(ProductIdOf(order), order.Info?.TransactionID, order));
                fetched.TrySetResult(owned);
            };
            Action<PurchasesFetchFailureDescription> failed = failure =>
                fetched.TrySetException(new FlockException($"The store could not list this account's purchases: {failure.failureReason} {failure.message}")
                {
                    Hint = "Check the device is online and signed in to the store, then restore again."
                });
            using (cancellationToken.Register(() => { restored.TrySetCanceled(); fetched.TrySetCanceled(); }))
            {
                string notRestored = await restored.Task;
                if (notRestored != null)
                    throw new FlockException($"The store did not restore this account's purchases: {notRestored}") { Hint = "Sign in to the store when it asks, then restore again." };
                _store.OnPurchasesFetched += listed;
                _store.OnPurchasesFetchFailed += failed;
                try
                {
                    _store.FetchPurchases();
                    return await fetched.Task;
                }
                finally
                {
                    _store.OnPurchasesFetched -= listed;
                    _store.OnPurchasesFetchFailed -= failed;
                }
            }
        }

        public void StopListening()
        {
            _store.OnPurchasePending -= HandlePending;
            _store.OnPurchaseDeferred -= HandleDeferred;
            _store.OnPurchaseFailed -= HandleFailed;
            _store.OnPurchasesFetched -= HandleFetched;
            _store.OnStoreConnected -= HandleConnected;
            _store.OnStoreDisconnected -= HandleDisconnected;
            _store.OnPurchasesFetchFailed -= HandleFetchFailed;
        }

        // The connect is awaited on its own task; listened to so Unity IAP does not warn that nobody listens.
        private static void HandleConnected() { }

        private static void HandleDisconnected(StoreConnectionFailureDescription failure)
        {
            if (FlockClient.IsInitialized)
                FlockClient.Instance.Logger.LogWarning($"The store disconnected ({failure.message}): purchases fail until it connects again. Check the device is online and signed in to the store.");
        }

        private static void HandleFetchFailed(PurchasesFetchFailureDescription failure)
        {
            if (FlockClient.IsInitialized)
                FlockClient.Instance.Logger.LogWarning($"The store could not list its unfinished purchases ({failure.failureReason}: {failure.message}); they are asked for again at the next sign-in, and the store hands them back at the next launch.");
        }

        internal void HandlePending(PendingOrder order)
        {
            _arrived.Add(order);
            HandOverSoon();
        }

        // Read from the fetch itself, so the game's own Unity IAP settings stay as the game set them.
        internal void HandleFetched(Orders orders)
        {
            foreach (PendingOrder order in orders.PendingOrders)
            {
                _arrived.Remove(order);
                OrderPaid?.Invoke(new FlockStoreOrder(ProductIdOf(order), order.Info.TransactionID, order));
            }
        }

        // Once Unity IAP's own call has ended, so a fetch under way has listed its orders.
        private void HandOverSoon()
        {
            if (_handingOver)
                return;
            _handingOver = true;
            SynchronizationContext mainThread = SynchronizationContext.Current;
            if (mainThread == null)
                HandOver();
            else
                mainThread.Post(state => HandOver(), null);
        }

        private void HandOver()
        {
            _handingOver = false;
            List<PendingOrder> arrived = new List<PendingOrder>(_arrived);
            _arrived.Clear();
            foreach (PendingOrder order in arrived)
                OrderPaid?.Invoke(new FlockStoreOrder(ProductIdOf(order), order.Info.TransactionID, order, true));
        }

        private void HandleDeferred(DeferredOrder order) => OrderDeferred?.Invoke(new FlockStoreOrder(ProductIdOf(order), order.Info?.TransactionID, order));

        private void HandleFailed(FailedOrder order)
            => OrderFailed?.Invoke(new FlockStoreFailure(_askedFor ?? ProductIdOf(order), ReasonOf(order.FailureReason), $"{order.FailureReason}: {order.Details}"));

        internal static string ReasonOf(PurchaseFailureReason reason)
        {
            switch (reason)
            {
                case PurchaseFailureReason.UserCancelled: return FlockStoreFailureReasons.Cancelled;
                case PurchaseFailureReason.DuplicateTransaction: return FlockStoreFailureReasons.AlreadyOwned;
                case PurchaseFailureReason.ExistingPurchasePending: return FlockStoreFailureReasons.AlreadyPending;
                case PurchaseFailureReason.PaymentDeclined: return FlockStoreFailureReasons.PaymentDeclined;
                case PurchaseFailureReason.ProductUnavailable: return FlockStoreFailureReasons.ProductUnavailable;
                case PurchaseFailureReason.PurchasingUnavailable:
                case PurchaseFailureReason.StoreNotConnected: return FlockStoreFailureReasons.StoreUnavailable;
                // Unity IAP 5.4 added UserNotAuthenticated, so it is read by name and 5.3 still compiles.
                default: return reason.ToString() == "UserNotAuthenticated" ? FlockStoreFailureReasons.NotSignedInToTheStore : FlockStoreFailureReasons.Unknown;
            }
        }

        private static string ProductIdOf(Order order)
        {
            IReadOnlyList<CartItem> items = order.CartOrdered?.Items();
            return items != null && items.Count > 0 ? items[0].Product?.definition?.storeSpecificId : null;
        }
    }
}
