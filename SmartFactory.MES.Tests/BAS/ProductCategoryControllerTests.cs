using Microsoft.AspNetCore.Mvc;
using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Controllers;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Tests.BAS;

public class ProductCategoryControllerTests : TestBase
{
    private ProductCategoryController CreateController(Mock<IPermissionService>? perm = null, bool ajax = false)
    {
        perm ??= FullPermMock();
        var mockUserCtx = new Mock<IUserContext>();
        mockUserCtx.Setup(x => x.PlantId).Returns("P001");

        // IPlantEntity global query filter reads context.CurrentPlantId at query time
        _context.CurrentPlantId = "P001";

        var ctrl = new ProductCategoryController(
            _context, mockUserCtx.Object, GetMockExportService().Object, perm.Object, GetMockLocalizerFactory().Object);
        ctrl.ControllerContext = GetControllerContext();
        if (ajax)
            ctrl.ControllerContext.HttpContext.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        return ctrl;
    }

    private static Mock<IPermissionService> FullPermMock()
    {
        var m = new Mock<IPermissionService>();
        m.Setup(x => x.CanRead(It.IsAny<string>())).ReturnsAsync(true);
        m.Setup(x => x.CanCreate(It.IsAny<string>())).ReturnsAsync(true);
        m.Setup(x => x.CanUpdate(It.IsAny<string>())).ReturnsAsync(true);
        m.Setup(x => x.CanDelete(It.IsAny<string>())).ReturnsAsync(true);
        m.Setup(x => x.CanPrint(It.IsAny<string>())).ReturnsAsync(true);
        return m;
    }

    /// <summary>
    /// 唯讀角色：進得了 Index（R23 讀取閘門走 CanRead），但不得新增/修改/刪除/列印。
    /// CanRead 若一併給 false，Index 會回 Forbid 而測不到 ViewBag 旗標本身。
    /// </summary>
    private static Mock<IPermissionService> NoPermMock()
    {
        var m = new Mock<IPermissionService>();
        m.Setup(x => x.CanRead(It.IsAny<string>())).ReturnsAsync(true);
        m.Setup(x => x.CanCreate(It.IsAny<string>())).ReturnsAsync(false);
        m.Setup(x => x.CanUpdate(It.IsAny<string>())).ReturnsAsync(false);
        m.Setup(x => x.CanDelete(It.IsAny<string>())).ReturnsAsync(false);
        m.Setup(x => x.CanPrint(It.IsAny<string>())).ReturnsAsync(false);
        return m;
    }

    // ── Index ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Index_NotSearched_ReturnsNullModel()
    {
        var result = await CreateController().Index(null, null, null, null, searched: false);
        var view = Assert.IsType<ViewResult>(result);
        Assert.Null(view.Model);
    }

    [Fact]
    public async Task Index_Searched_ReturnsPaginatedList()
    {
        _context.ProductCategories.Add(new ProductCategory
        {
            CategoryCode = "CAT01", CategoryName = "原料類",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var result = await CreateController().Index(null, null, null, null, searched: true);
        var view = Assert.IsType<ViewResult>(result);
        var model = Assert.IsAssignableFrom<PaginatedList<ProductCategory>>(view.Model);
        Assert.Equal(1, model.TotalItems);
    }

    [Fact]
    public async Task Index_SearchTerm_FiltersCorrectly()
    {
        // Use ASCII names to avoid potential InMemory LINQ evaluation quirks with multi-byte chars
        _context.ProductCategories.AddRange(
            new ProductCategory { CategoryCode = "RAW", CategoryName = "RawMaterial", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
            new ProductCategory { CategoryCode = "FIN", CategoryName = "FinishedGoods", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await _context.SaveChangesAsync();

        var result = await CreateController().Index("raw", null, null, null, searched: true);
        var model = Assert.IsAssignableFrom<PaginatedList<ProductCategory>>(
            Assert.IsType<ViewResult>(result).Model);
        Assert.Equal(1, model.TotalItems);
        Assert.Equal("RAW", model.First().CategoryCode);
    }

    // ── Create ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Create_Get_ReturnsPartialViewWhenAjax()
    {
        var result = await CreateController(ajax: true).Create();
        var view = Assert.IsType<PartialViewResult>(result);
        Assert.Equal("_ProductCategoryForm", view.ViewName);
    }

    [Fact]
    public async Task Create_Post_AddsRecord_AndReturnsSuccessJson()
    {
        var ctrl = CreateController(ajax: true);  // sets _context.CurrentPlantId = "P001"
        var model = new ProductCategory
        {
            CategoryCode = "NEW01", CategoryName = "NewCategory",
            CostMethod = CostMethod.Fifo, IsActive = true
        };

        var result = await ctrl.Create(model);
        var json = Assert.IsType<JsonResult>(result);
        dynamic data = json.Value!;
        Assert.True((bool)data.GetType().GetProperty("success")!.GetValue(data));
        Assert.Equal(1, _context.ProductCategories.Count());
    }

    [Fact]
    public async Task Create_Post_DuplicateCode_ReturnsValidationError()
    {
        _context.ProductCategories.Add(new ProductCategory
        {
            CategoryCode = "DUP", CategoryName = "已存在",            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var ctrl = CreateController(ajax: true);
        var result = await ctrl.Create(new ProductCategory { CategoryCode = "DUP", CategoryName = "重複" });

        var view = Assert.IsType<PartialViewResult>(result);
        Assert.False(ctrl.ModelState.IsValid);
    }

    // ── Edit ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Edit_Get_ExistingRecord_ReturnsForm()
    {
        _context.ProductCategories.Add(new ProductCategory
        {
            CategoryCode = "E01", CategoryName = "編輯類別",            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var result = await CreateController(ajax: true).Edit("E01");
        var view = Assert.IsType<PartialViewResult>(result);
        Assert.Equal("_ProductCategoryForm", view.ViewName);
    }

    [Fact]
    public async Task Edit_Get_NotFound_Returns404()
    {
        var result = await CreateController().Edit("NONE");
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Edit_Post_UpdatesRecord()
    {
        _context.ProductCategories.Add(new ProductCategory
        {
            CategoryCode = "U01", CategoryName = "舊名稱",            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var updated = new ProductCategory { CategoryCode = "U01", CategoryName = "新名稱", IsActive = true };
        var result = await CreateController(ajax: true).Edit("U01", updated);

        var json = Assert.IsType<JsonResult>(result);
        dynamic data = json.Value!;
        Assert.True((bool)data.GetType().GetProperty("success")!.GetValue(data));

        var saved = await _context.ProductCategories.FindAsync("U01");
        Assert.Equal("新名稱", saved!.CategoryName);
    }

    // ── Edit：成本計算方式有庫存不得變更 ──────────────────────────────────────

    private async Task SeedCategoryWithStockAsync(string cat, string plant, decimal qty)
    {
        _context.ProductCategories.Add(new ProductCategory
        {
            CategoryCode = cat, CategoryName = "類別", CostMethod = CostMethod.MovingAverage,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        _context.Products.Add(new Product { ProductCode = cat + "-P", ProductName = "品號", CategoryCode = cat });
        if (qty != 0m)
            _context.Inventories.Add(new Inventory
            {
                PlantId = plant, ProductCode = cat + "-P", LocationCode = "LOC1", LotNo = "", QtyOnHand = qty,
            });
        await _context.SaveChangesAsync();
    }

    [Fact]
    public async Task Edit_Post_ChangeCostMethod_WithStockInAnyPlant_Rejected()
    {
        // 庫存在另一廠：類別是全域主檔，跨廠也要擋（查詢須 IgnoreQueryFilters）
        await SeedCategoryWithStockAsync("CM1", "P002", 5m);

        var updated = new ProductCategory { CategoryCode = "CM1", CategoryName = "類別", CostMethod = CostMethod.Fifo, IsActive = true };
        var result = await CreateController(ajax: true).Edit("CM1", updated);

        Assert.IsType<PartialViewResult>(result);
        _context.ChangeTracker.Clear();
        var saved = await _context.ProductCategories.FindAsync("CM1");
        Assert.Equal(CostMethod.MovingAverage, saved!.CostMethod);
    }

    [Fact]
    public async Task Edit_Post_ChangeCostMethod_NoStock_Saved()
    {
        await SeedCategoryWithStockAsync("CM2", "P001", 0m);

        var updated = new ProductCategory { CategoryCode = "CM2", CategoryName = "類別", CostMethod = CostMethod.Fifo, IsActive = true };
        var result = await CreateController(ajax: true).Edit("CM2", updated);

        Assert.IsType<JsonResult>(result);
        var saved = await _context.ProductCategories.FindAsync("CM2");
        Assert.Equal(CostMethod.Fifo, saved!.CostMethod);
    }

    [Fact]
    public async Task Edit_Post_SameCostMethod_WithStock_OtherFieldsSaved()
    {
        await SeedCategoryWithStockAsync("CM3", "P001", 5m);

        var updated = new ProductCategory { CategoryCode = "CM3", CategoryName = "改名", CostMethod = CostMethod.MovingAverage, IsActive = true };
        var result = await CreateController(ajax: true).Edit("CM3", updated);

        Assert.IsType<JsonResult>(result);
        var saved = await _context.ProductCategories.FindAsync("CM3");
        Assert.Equal("改名", saved!.CategoryName);
    }

    // ── Delete ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Delete_NotInUse_RemovesRecord()
    {
        _context.ProductCategories.Add(new ProductCategory
        {
            CategoryCode = "DEL01", CategoryName = "可刪除",            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var result = await CreateController(ajax: true).DeleteConfirmed("DEL01");
        var json = Assert.IsType<JsonResult>(result);
        dynamic data = json.Value!;
        Assert.True((bool)data.GetType().GetProperty("success")!.GetValue(data));
        Assert.Equal(0, _context.ProductCategories.Count());
    }

    [Fact]
    public async Task Delete_InUseByProduct_ReturnsFailure()
    {
        _context.ProductCategories.Add(new ProductCategory
        {
            CategoryCode = "USED", CategoryName = "使用中",            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        _context.Products.Add(new Product
        {
            ProductCode = "P01", ProductName = "產品",            CategoryCode = "USED", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var result = await CreateController(ajax: true).DeleteConfirmed("USED");
        var json = Assert.IsType<JsonResult>(result);
        dynamic data = json.Value!;
        Assert.False((bool)data.GetType().GetProperty("success")!.GetValue(data));
        Assert.Equal(1, _context.ProductCategories.Count()); // 未刪除
    }

    // ── Permission gate ──────────────────────────────────────────────────────

    [Fact]
    public async Task Index_SetsCanCreate_FromPermissionService()
    {
        var perm = NoPermMock();
        var result = await CreateController(perm).Index(null, null, null, null, searched: false);
        var view = Assert.IsType<ViewResult>(result);
        Assert.False((bool)view.ViewData["CanCreate"]!);
    }
}
