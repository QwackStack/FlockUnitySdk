using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Flock.Models;
using UnityEngine;

namespace Flock.Editor.Codegen
{
    // Emits typed shop accessors plus enum-keyed Purchase / ConsumeOne / AddGameFunds / GetMyInventory extensions.
    // FlockShopItemId maps each item, wallet or real money, to its string id; FlockFundId maps each currency name to itself
    // (name-based, not id-based — ShopItem.Currency is the name string). AddGameFunds resolves the
    // player's wallet by the currency-tagged template id baked at sync time.
    internal static class ShopEmitter
    {
        internal sealed class ShopItemEntry
        {
            public string Member;
            public string Id;
            public int Price;
            public string Currency;
            public string ShopName;
        }

        public static int Emit(IList<Shop> shops, IList<PlayerTemplateSchema> playerTemplates, string outputDir)
        {
            Directory.CreateDirectory(outputDir);

            List<Shop> ordered = (shops ?? new List<Shop>())
                .Where(s => s != null && !string.IsNullOrEmpty(s.Id) && !string.IsNullOrEmpty(s.Name))
                .OrderBy(s => s.Id, StringComparer.Ordinal)
                .ToList();

            // Shop accessor: stable PascalCase name -> shop.
            HashSet<string> shopNames = new HashSet<string>();
            List<KeyValuePair<string, Shop>> shopByName = new List<KeyValuePair<string, Shop>>();
            foreach (Shop shop in ordered)
                shopByName.Add(new KeyValuePair<string, Shop>(
                    CodeGenNamingHelpers.UnDuplicate(CodeGenNamingHelpers.ToPascalCase(shop.Name), shopNames), shop));

            // Item enum member -> item (distinct items across all shops).
            HashSet<string> itemMembers = new HashSet<string>();
            HashSet<string> seenItemIds = new HashSet<string>(StringComparer.Ordinal);
            List<ShopItemEntry> itemEntries = new List<ShopItemEntry>();
            foreach (Shop shop in ordered)
            {
                if (shop.ShopItems == null) continue;
                foreach (ShopItem item in shop.ShopItems
                    .Where(i => i != null && !string.IsNullOrEmpty(i.Id) && !string.IsNullOrEmpty(i.Name))
                    .OrderBy(i => i.Id, StringComparer.Ordinal))
                {
                    if (!seenItemIds.Add(item.Id)) continue;
                    itemEntries.Add(new ShopItemEntry
                    {
                        Member = CodeGenNamingHelpers.UnDuplicate(CodeGenNamingHelpers.ToPascalCase(item.Name), itemMembers),
                        Id = item.Id,
                        Price = item.Price,
                        Currency = item.Currency ?? "",
                        ShopName = shop.Name ?? ""
                    });
                }
            }

            // Fund enum member -> currency name (distinct game currencies the shops price in); a real-money currency is never a wallet fund.
            HashSet<string> fundMembers = new HashSet<string>();
            SortedSet<string> currencyNames = new SortedSet<string>(StringComparer.Ordinal);
            foreach (Shop shop in ordered)
                if (shop.ShopItems != null)
                    foreach (ShopItem item in shop.ShopItems)
                        if (item != null && !item.IsRealMoney && !string.IsNullOrEmpty(item.Currency))
                            currencyNames.Add(item.Currency);
            // After the shops' own: Unity saves an enum field as its number, so the numbers a game saved must not move.
            List<string> onlyInTheWallet = WalletCurrencies(playerTemplates).Where(held => !currencyNames.Contains(held)).Distinct().OrderBy(held => held, StringComparer.Ordinal).ToList();

            List<KeyValuePair<string, string>> fundByMember = new List<KeyValuePair<string, string>>();
            foreach (string currencyName in currencyNames.Concat(onlyInTheWallet))
                fundByMember.Add(new KeyValuePair<string, string>(
                    CodeGenNamingHelpers.UnDuplicate(SanitizeIdentifier(currencyName), fundMembers), currencyName));

            // The wallet is the player template tagged "currency"; bake its id so the generated AddGameFunds
            // resolves the row directly by id (skips the runtime fetch-all-templates tag scan). Empty -> resolve by tag.
            string currencyTemplateId = playerTemplates?.FirstOrDefault(IsTheWallet)?.Id ?? "";

            if (fundByMember.Count > 0 && string.IsNullOrEmpty(currencyTemplateId))
                Debug.LogWarning("[Flock Codegen] Shop currencies exist but no player template is tagged \"currency\" — generated AddGameFunds(FlockFundId) will throw at runtime. Tag your wallet/currency template \"currency\".");

            File.WriteAllText(Path.Combine(outputDir, "FlockShopCatalog.g.cs"), BuildSource(shopByName, itemEntries, fundByMember, currencyTemplateId));
            Debug.Log($"[Flock Codegen] Shops: emitted {shopByName.Count} accessor(s), {itemEntries.Count} item id(s), {fundByMember.Count} fund(s).");
            return shopByName.Count;
        }

        // The currencies the wallet itself holds, which is where the server looks a grant up: one no shop sells for can still be granted.
        private static IEnumerable<string> WalletCurrencies(IList<PlayerTemplateSchema> playerTemplates)
        {
            PlayerTemplateSchema wallet = (playerTemplates ?? new List<PlayerTemplateSchema>()).FirstOrDefault(IsTheWallet);
            TypedSchema held = wallet?.Schema?.FirstOrDefault(f => f != null && f.FieldName == "game_currencies");
            return (held?.SchemaAsList() ?? new List<TypedSchema>()).Where(f => !string.IsNullOrEmpty(f?.FieldName)).Select(f => f.FieldName);
        }

        private static bool IsTheWallet(PlayerTemplateSchema template)
            => template != null && !string.IsNullOrEmpty(template.Id) && string.Equals(template.Tag, "currency", StringComparison.OrdinalIgnoreCase);

        // Turns an arbitrary string into a valid C# identifier: non-alphanumeric -> underscore, leading
        // underscore inserted when the string starts with a digit.
        private static string SanitizeIdentifier(string s)
        {
            if (string.IsNullOrEmpty(s)) return "_";
            StringBuilder sb = new StringBuilder(s.Length + 1);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            if (char.IsDigit(sb[0])) sb.Insert(0, '_');
            return sb.ToString();
        }

        internal static string BuildSource(
            List<KeyValuePair<string, Shop>> shops,
            List<ShopItemEntry> items,
            List<KeyValuePair<string, string>> funds,
            string currencyTemplateId)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("// <auto-generated>");
            sb.AppendLine("//   Generated by Flock Codegen. Do not edit by hand.");
            sb.AppendLine("// </auto-generated>");
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Threading;");
            sb.AppendLine("using System.Threading.Tasks;");
            sb.AppendLine("using Flock.Models;");
            sb.AppendLine("using Flock.Providers;");
            sb.AppendLine();
            sb.AppendLine("namespace Flock.Generated.Shops");
            sb.AppendLine("{");

            if (items.Count > 0)
            {
                sb.AppendLine("    public enum FlockShopItemId");
                sb.AppendLine("    {");
                foreach (ShopItemEntry entry in items)
                {
                    // No price: prices change on the dashboard without a sync, and the drift hash leaves them out.
                    sb.AppendLine($"        /// <summary>Sold in {CodeGenNamingHelpers.SanitizeForLineComment(entry.ShopName)}.</summary>");
                    sb.AppendLine($"        {entry.Member},");
                }
                sb.AppendLine("    }");
                sb.AppendLine();
            }

            if (funds.Count > 0)
            {
                sb.AppendLine("    public enum FlockFundId");
                sb.AppendLine("    {");
                foreach (KeyValuePair<string, string> f in funds)
                    sb.AppendLine($"        {f.Key},");
                sb.AppendLine("    }");
                sb.AppendLine();
            }

            sb.AppendLine("    public static class FlockShopExtensions");
            sb.AppendLine("    {");

            foreach (KeyValuePair<string, Shop> kv in shops)
            {
                sb.AppendLine($"        public static Task<Shop> Get{kv.Key}ShopAsync(this FlockShopProvider provider, CancellationToken cancellationToken = default)");
                sb.AppendLine($"            => provider.GetByIdAsync(\"{CodeGenNamingHelpers.EscapeStringLiteral(kv.Value.Id)}\", cancellationToken);");
                sb.AppendLine();
            }

            if (items.Count > 0)
            {
                sb.AppendLine("        public static Task<PurchaseResult> PurchaseAsync(this FlockShopProvider provider, FlockShopItemId item, CancellationToken cancellationToken = default)");
                sb.AppendLine("            => provider.PurchaseAsync(item.ShopItemId(), cancellationToken);");
                sb.AppendLine();
                sb.AppendLine("        public static Task<ConsumeResult> ConsumeOneAsync(this FlockShopProvider provider, FlockShopItemId item, CancellationToken cancellationToken = default)");
                sb.AppendLine("            => provider.ConsumeOneAsync(item.ShopItemId(), cancellationToken);");
                sb.AppendLine();
                sb.AppendLine("        /// <summary>The shop item's id, for calls that take one.</summary>");
                sb.AppendLine("        public static string ShopItemId(this FlockShopItemId item)");
                sb.AppendLine("        {");
                sb.AppendLine("            switch (item)");
                sb.AppendLine("            {");
                foreach (ShopItemEntry entry in items)
                    sb.AppendLine($"                case FlockShopItemId.{entry.Member}: return \"{CodeGenNamingHelpers.EscapeStringLiteral(entry.Id)}\";");
                sb.AppendLine("                default: throw new ArgumentOutOfRangeException(nameof(item));");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            sb.AppendLine("        public static Task<PaginatedResponse<PlayerInventory>> GetMyInventoryAsync(this FlockShopProvider provider, int page = 1, int limit = 100, CancellationToken cancellationToken = default)");
            sb.AppendLine("            => provider.GetPlayerInventoryAsync(page: page, limit: limit, cancellationToken: cancellationToken);");
            sb.AppendLine();

            // Decided here, not with an #if in the generated file: the game's own scripts never see the package's defines.
#if !FLOCK_NO_PLAYER && !FLOCK_NO_COMMANDS
            if (funds.Count > 0)
            {
                if (!string.IsNullOrEmpty(currencyTemplateId))
                {
                    sb.AppendLine($"        private const string CurrencyTemplateId = \"{CodeGenNamingHelpers.EscapeStringLiteral(currencyTemplateId)}\";");
                    sb.AppendLine();
                    sb.AppendLine("        public static Task<PlayerData> AddGameFundsAsync(this FlockCommandProvider commands, FlockFundId fund, int amount, CancellationToken cancellationToken = default)");
                    sb.AppendLine("            => commands.AddGameFundsAsync(FundCurrency(fund), amount, CurrencyTemplateId, cancellationToken);");
                }
                else
                {
                    sb.AppendLine("        public static Task<PlayerData> AddGameFundsAsync(this FlockCommandProvider commands, FlockFundId fund, int amount, CancellationToken cancellationToken = default)");
                    sb.AppendLine("            => commands.AddGameFundsAsync(FundCurrency(fund), amount, cancellationToken);");
                }
                sb.AppendLine();
                sb.AppendLine("        private static string FundCurrency(FlockFundId fund)");
                sb.AppendLine("        {");
                sb.AppendLine("            switch (fund)");
                sb.AppendLine("            {");
                foreach (KeyValuePair<string, string> f in funds)
                    sb.AppendLine($"                case FlockFundId.{f.Key}: return \"{CodeGenNamingHelpers.EscapeStringLiteral(f.Value)}\";");
                sb.AppendLine("                default: throw new ArgumentOutOfRangeException(nameof(fund));");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
            }
#endif

            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
