using System.Reflection;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests
{
    /// <summary>
    /// 走訪全部動作的參數，確認請求帶不進伺服器決定的欄位（見 <see cref="ServerManagedFieldBinding"/>）。
    /// 查的是執行中應用程式的繫結中繼資料與 EF 模型，所以 Program.cs 少了註冊、或新資料表沒被認出來都會紅。
    /// </summary>
    [Collection("Integration")]
    public class RequestBindingSurfaceTests(TestWebApplicationFactory factory)
    {
        private static readonly string[] ApprovalFields = ["ApprovalStatus", "ApprovalRequestId", "ApprovedBy", "ApprovedAt"];

        private sealed record Field(string Path, Type Container, string Name, bool Bindable, bool FromBody)
        {
            /// <summary>表單真的送這份明細，實體上明確標了開放。</summary>
            public bool OptedIn => Container.GetProperty(Name)?.GetCustomAttribute<BindingBehaviorAttribute>()?.Behavior == BindingBehavior.Optional;
        }

        private Dictionary<Type, IEntityType> EntityTypes()
        {
            using var scope = factory.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Model.GetEntityTypes()
                .Where(e => !e.IsOwned() && !e.HasSharedClrType).ToDictionary(e => e.ClrType);
        }

        /// <summary>每個動作的每個參數（含控制器屬性），展開到巢狀物件與明細的每一個欄位。</summary>
        private List<Field> Fields()
        {
            var metadata = factory.Services.GetRequiredService<IModelMetadataProvider>();
            var fields = new List<Field>();
            foreach (var action in factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
                         .ActionDescriptors.Items.OfType<ControllerActionDescriptor>())
                foreach (var p in action.Parameters.Concat(action.BoundProperties))
                {
                    var source = p.BindingInfo?.BindingSource;
                    if (source == BindingSource.Services || source == BindingSource.Special) continue;
                    Expand(metadata.GetMetadataForType(p.ParameterType),
                        $"{action.ControllerName}.{action.ActionName}({p.Name})", source == BindingSource.Body, [], fields);
                }
            return fields;
        }

        private static void Expand(ModelMetadata type, string path, bool body, HashSet<Type> parents, List<Field> fields)
        {
            while (type.IsEnumerableType && type.ElementMetadata is { } element) (type, path) = (element, path + "[]");
            if (!type.IsComplexType || !parents.Add(type.ModelType)) return;
            foreach (var p in type.Properties)
            {
                fields.Add(new($"{path}.{p.PropertyName}", type.ModelType, p.PropertyName!, p.IsBindingAllowed, body));
                // 不綁定的分支不必往下看；JSON 不理會這個旗標，要看到底
                if (p.IsBindingAllowed || body) Expand(p, $"{path}.{p.PropertyName}", body, parents, fields);
            }
            parents.Remove(type.ModelType);
        }

        [Fact]
        public void 表單參數_伺服器決定的欄位與關聯都不綁定()
        {
            var entities = EntityTypes();
            var fields = Fields().Where(f => !f.FromBody && entities.ContainsKey(f.Container)).ToList();

            bool ServerManaged(Field f) =>
                f.Name == nameof(IPlantEntity.PlantId) && typeof(IPlantEntity).IsAssignableFrom(f.Container)
                || f.Name is nameof(IDataAuthEntity.CreatedByRoleId) or nameof(IDataAuthEntity.OrganizationUnitPath)
                    && typeof(IDataAuthEntity).IsAssignableFrom(f.Container)
                || ApprovalFields.Contains(f.Name)
                || (entities[f.Container].FindNavigation(f.Name) ?? (object?)entities[f.Container].FindSkipNavigation(f.Name)) != null
                    && !f.OptedIn;

            var managed = fields.Where(ServerManaged).ToList();
            Assert.Contains(managed, f => f.Path == "ApprovalTemplate.Create(template).PlantId");   // 真的有走到
            Assert.Contains(managed, f => f.Path == "ApprovalTemplate.Create(template).Steps");
            var open = managed.Where(f => f.Bindable && !ServerManagedFieldBinding.Exceptions.Contains((f.Container, f.Name))).ToList();
            Assert.True(open.Count == 0,
                "請求可以自帶伺服器決定的欄位；確定要讓畫面指定，才登記到 ServerManagedFieldBinding.Exceptions 並寫理由：\n  "
                + string.Join("\n  ", open.Select(f => f.Path).Distinct()));
        }

        [Fact]
        public void JSON參數_不直接收資料表的型別()
        {
            var entities = EntityTypes();
            var body = Fields().Where(f => f.FromBody).ToList();
            Assert.NotEmpty(body);
            var bad = body.Where(f => entities.ContainsKey(f.Container)).Select(f => f.Path).Distinct().ToList();
            Assert.True(bad.Count == 0, "JSON 請求直接還原成資料表型別，擋不住多帶的欄位；改用專屬的請求型別：\n  " + string.Join("\n  ", bad));
        }

        [Fact]
        public void 資料表清單_與EF模型一致()
        {
            var known = ServerManagedFieldBinding.EntityTypesOf(typeof(ApplicationDbContext));
            var missing = EntityTypes().Keys.Where(t => !known.Contains(t)).Select(t => t.FullName).ToList();
            Assert.True(missing.Count == 0, "這些資料表在 ApplicationDbContext 沒有 DbSet，欄位不會被擋：\n  " + string.Join("\n  ", missing));
        }

        [Fact]
        public void 例外清單_每一項都還有畫面在用()
        {
            var used = Fields().Where(f => f.Bindable).Select(f => (f.Container, f.Name)).ToHashSet();
            Assert.All(ServerManagedFieldBinding.Exceptions, k => Assert.Contains(k, used));
        }
    }
}
