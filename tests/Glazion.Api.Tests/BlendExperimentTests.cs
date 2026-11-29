using Glazion.Api.Contracts;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Experiments;
using Glazion.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Tests;

/// <summary>The cups of a triaxial and a quadriaxial blend (the client's prototype, 2026-11-27).</summary>
public sealed class BlendMathTests
{
    [Theory]
    [InlineData(4, 10)]
    [InlineData(5, 15)]
    [InlineData(6, 21)]
    [InlineData(11, 66)]
    public void A_triangle_of_n_rows_has_n_times_n_plus_one_over_two_cups_whose_shares_add_up_to_one(int rows, int cups)
    {
        var points = BlendMath.Triangle(rows);
        Assert.Equal(cups, points.Count);
        Assert.Equal(cups, BlendMath.CupCount(BlendMath.Triaxial, rows));
        Assert.All(points, p => Assert.Equal(1, p.Shares.Sum(), 9));
        Assert.Equal(Enumerable.Range(1, cups), points.Select(p => p.Number));
    }

    [Fact]
    public void The_corners_hold_one_material_each_and_the_inside_mixes_all_three()
    {
        var points = BlendMath.Triangle(6);
        Assert.Equal([1.0, 0, 0], points[0].Shares);   // top: A
        Assert.Equal([0, 1.0, 0], points[15].Shares);  // bottom left: B (cup 16)
        Assert.Equal([0, 0, 1.0], points[20].Shares);  // bottom right: C (cup 21)
        // Cup 13, row 5, third cup: 1.2% / 2.4% / 2.4% of a 6% total.
        Assert.Equal((5, 3), (points[12].Row, points[12].Column));
        Assert.Equal([1.2, 2.4, 2.4], BlendMath.Percents(points[12], 6));
    }

    [Fact]
    public void A_square_mixes_each_edge_from_its_two_corners_and_the_centre_holds_a_quarter_of_each()
    {
        var points = BlendMath.Square(5);
        Assert.Equal(25, points.Count);
        Assert.All(points, p => Assert.Equal(1, p.Shares.Sum(), 9));
        Assert.Equal([1.0, 0, 0, 0], points[0].Shares);   // top left: A
        Assert.Equal([0, 1.0, 0, 0], points[4].Shares);   // top right: B
        Assert.Equal([0, 0, 1.0, 0], points[20].Shares);  // bottom left: C
        Assert.Equal([0, 0, 0, 1.0], points[24].Shares);  // bottom right: D
        Assert.Equal([3.0, 3, 0, 0], BlendMath.Percents(points[2], 6)); // top edge, middle
        Assert.Equal([1.5, 1.5, 1.5, 1.5], BlendMath.Percents(points[12], 6)); // centre
    }
}

public sealed class BlendExperimentTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        public GlazionDbContext Db { get; } = new(new DbContextOptionsBuilder<GlazionDbContext>().UseInMemoryDatabase("blends-" + Guid.NewGuid()).Options);
        public AppUser Admin { get; } = new() { Id = Guid.NewGuid(), Username = "admin", Role = UserRole.Admin, Status = AccountStatus.Active };
        public AppUser Emily { get; } = new() { Id = Guid.NewGuid(), Username = "emily", Role = UserRole.User, Status = AccountStatus.Active, ParticipantCode = "P2" };
        public LabCodeService LabCodes { get; }
        public ExperimentService Experiments { get; }
        public BaseGlaze Base { get; private set; } = null!;

        public Fixture()
        {
            LabCodes = new LabCodeService(Db);
            Experiments = new ExperimentService(Db, LabCodes, Options.Create(new IngestionOptions()), NullLogger<ExperimentService>.Instance);
        }

        public async Task<Fixture> InitAsync()
        {
            Db.Users.AddRange(Admin, Emily);
            await Db.SaveChangesAsync();
            Base = await LabCodes.RegisterBaseAsync(Emily, "Studio Clear", null, [new MaterialRow("Silica", 30, "%"), new MaterialRow("Kaolin", 70, "%")], null, null, Admin.Id, CancellationToken.None);
            return this;
        }

        public static readonly string[] Three = ["Cobalt Carbonate", "Red Iron Oxide", "Copper Carbonate"];

        public Task<ExperimentDto> CreateAsync(BlendInput blend, IReadOnlyList<string>? clayBodies = null) => Experiments.CreateAsync(
            new CreateExperimentRequest(null, Base.Code, Emily.Id, null, 100, 60, 3, clayBodies, null, null, blend), Admin.Id, CancellationToken.None);

        public Task<ExperimentDto> TriaxialAsync(int rows = 6, double total = 6) => CreateAsync(new BlendInput("triaxial", Three, total, rows));

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<string> CodeOf(Task task) => (await Assert.ThrowsAsync<ApiProblemException>(() => task)).Code;

    [Fact]
    public async Task A_triaxial_gives_every_cup_its_recipe_code_in_cup_order_with_the_grams_to_weigh()
    {
        await using var f = await new Fixture().InitAsync();
        var e = await f.TriaxialAsync();
        Assert.Equal(("triaxial", 21, 21), (e.Kind, e.CupCount, e.Blend!.Cups.Count));
        Assert.Equal((0, 21, false), (e.Progress.StepsDone, e.Progress.StepsTotal, e.Finished));
        Assert.Empty(e.Stages);
        Assert.Equal(Enumerable.Range(1, 21).Select(n => $"P2-B1-{n}"), e.Blend.Cups.Select(c => c.RecipeCode));
        Assert.Equal("B1 + 6% Cobalt Carbonate", e.Blend.Cups[0].RecipeName);

        var cup13 = e.Blend.Cups[12];
        Assert.Equal((5, 3), (cup13.Row, cup13.Column));
        Assert.Equal(["Cobalt Carbonate", "Red Iron Oxide", "Copper Carbonate"], cup13.Materials.Select(m => m.Material));
        Assert.Equal([1.2, 2.4, 2.4], cup13.Materials.Select(m => m.Percent));
        Assert.Equal([1.2, 2.4, 2.4], cup13.Materials.Select(m => m.Grams)); // of 100 g dry base
        Assert.Equal("B1 + 1.2% Cobalt Carbonate + 2.4% Red Iron Oxide + 2.4% Copper Carbonate", cup13.RecipeName);
        Assert.Single(e.Blend.Cups[15].Materials); // a corner holds one material

        var recipe = await f.Db.Recipes.AsNoTracking().SingleAsync(r => r.Code == "P2-B1-13");
        Assert.Contains("Red Iron Oxide", recipe.AdditionsJson);
        Assert.Equal(f.Emily.Id, recipe.OwnerUserId);
    }

    [Fact]
    public async Task A_cup_whose_mix_the_base_already_has_takes_that_recipe_instead_of_a_new_code()
    {
        await using var f = await new Fixture().InitAsync();
        // The base already has 6% cobalt (from a line blend, say): the triaxial's top corner is that recipe.
        await f.LabCodes.RegisterVariationAsync(f.Base, "B1 + 6% Cobalt", null, [new MaterialRow("cobalt carbonate", 6, "%")], f.Emily.Id, CancellationToken.None);
        var e = await f.TriaxialAsync();
        Assert.Equal(("P2-B1-1", true), (e.Blend!.Cups[0].RecipeCode, e.Blend.Cups[0].Reused));
        Assert.Equal(("P2-B1-2", false), (e.Blend.Cups[1].RecipeCode, e.Blend.Cups[1].Reused));
        Assert.Equal("P2-B1-21", e.Blend.Cups[20].RecipeCode);

        // The same blend again (another participant, another week): every mix is known, so no new codes.
        var again = await f.TriaxialAsync();
        Assert.All(again.Blend!.Cups, c => Assert.True(c.Reused));
        Assert.Equal(e.Blend.Cups.Select(c => c.RecipeCode), again.Blend.Cups.Select(c => c.RecipeCode));
        Assert.Equal(21, await f.Db.Recipes.CountAsync());
    }

    [Fact]
    public async Task Mixing_a_cup_makes_one_tile_per_clay_body_waiting_for_the_check_and_can_be_taken_back_until_then()
    {
        await using var f = await new Fixture().InitAsync();
        var e = await f.TriaxialAsync(rows: 4);
        e = await f.Experiments.MixCupAsync(e.Id, 3, f.Emily.Id, false, CancellationToken.None);
        Assert.Equal((1, 10, 3), (e.Progress.StepsDone, e.Progress.StepsTotal, e.Progress.Tiles));
        Assert.NotNull(e.Blend!.Cups[2].MixedAt);
        Assert.Equal("emily", e.Blend.Cups[2].MixedByUsername);
        var tasks = await f.Db.TileTasks.AsNoTracking().ToListAsync();
        Assert.Equal(3, tasks.Count); // porcelain, stoneware, red clay
        Assert.All(tasks, t => Assert.Equal((e.Blend.Cups[2].RecipeId!.Value, f.Emily.Id, true, (DateTimeOffset?)null), (t.RecipeId, t.AssignedUserId, t.DoneAt != null, t.ApprovedAt)));

        // Saying it twice changes nothing.
        await f.Experiments.MixCupAsync(e.Id, 3, f.Emily.Id, false, CancellationToken.None);
        Assert.Equal(3, await f.Db.TileTasks.CountAsync());

        // Taken back before the check: the tiles go.
        e = await f.Experiments.UnmixCupAsync(e.Id, 3, f.Emily.Id, false, CancellationToken.None);
        Assert.Null(e.Blend!.Cups[2].MixedAt);
        Assert.Equal(0, await f.Db.TileTasks.CountAsync());

        // Once the admin has checked a tile, it stays mixed.
        await f.Experiments.MixCupAsync(e.Id, 3, f.Emily.Id, false, CancellationToken.None);
        var first = await f.Db.TileTasks.FirstAsync();
        first.ApprovedAt = DateTimeOffset.UtcNow;
        await f.Db.SaveChangesAsync();
        Assert.Equal("cup_checked", await CodeOf(f.Experiments.UnmixCupAsync(e.Id, 3, f.Emily.Id, false, CancellationToken.None)));

        // Every cup mixed: finished.
        foreach (var n in Enumerable.Range(1, 10)) e = await f.Experiments.MixCupAsync(e.Id, n, f.Emily.Id, false, CancellationToken.None);
        Assert.True(e.Finished);
        Assert.Equal(30, e.Progress.Tiles);
    }

    [Fact]
    public async Task A_blend_has_no_steps_and_a_line_blend_has_no_blend_cups()
    {
        await using var f = await new Fixture().InitAsync();
        var blend = await f.TriaxialAsync(rows: 3);
        Assert.Equal("blend_experiment", await CodeOf(f.Experiments.StartStepAsync(blend.Id, f.Emily.Id, false, CancellationToken.None)));
        Assert.Equal("blend_experiment", await CodeOf(f.Experiments.DippedAsync(blend.Id, new DippedRequest(), f.Emily.Id, false, CancellationToken.None)));
        Assert.Equal("blend_experiment", await CodeOf(f.Experiments.RefillAsync(blend.Id, 1, new RefillRequest(50, 30), f.Emily.Id, false, CancellationToken.None)));

        var line = await f.Experiments.CreateAsync(new CreateExperimentRequest(null, f.Base.Code, f.Emily.Id, 3, 100, 60, 3, null, 10,
            [new ExperimentStageInput("Chrome Oxide", null, 1, 1, null, null)]), f.Admin.Id, CancellationToken.None);
        Assert.Equal(("line", null), (line.Kind, line.Blend));
        Assert.Equal("line_experiment", await CodeOf(f.Experiments.MixCupAsync(line.Id, 1, f.Emily.Id, false, CancellationToken.None)));

        // Someone else's blend is not found for a participant.
        Assert.Equal("experiment_not_found", await CodeOf(f.Experiments.MixCupAsync(blend.Id, 1, f.Admin.Id, false, CancellationToken.None)));
    }

    [Theory]
    [InlineData("triaxial", 2, 6, 6, "blend.materials")]
    [InlineData("quadriaxial", 3, 6, 5, "blend.materials")]
    [InlineData("triaxial", 3, 0, 6, "blend.totalPercent")]
    [InlineData("triaxial", 3, 120, 6, "blend.totalPercent")]
    [InlineData("triaxial", 3, 6, 16, "blend.size")]
    [InlineData("quadriaxial", 4, 6, 11, "blend.size")]
    [InlineData("hexaxial", 3, 6, 6, "blend.kind")]
    public async Task A_blend_needs_one_material_per_corner_a_total_and_a_size_in_range(string kind, int materials, double total, int size, string field)
    {
        await using var f = await new Fixture().InitAsync();
        var names = new[] { "Cobalt Carbonate", "Red Iron Oxide", "Copper Carbonate", "Chrome Oxide" }.Take(materials).ToList();
        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => f.CreateAsync(new BlendInput(kind, names, total, size)));
        Assert.Contains(field, ((Dictionary<string, string[]>)ex.Extensions["errors"]!).Keys);
    }

    [Fact]
    public async Task The_same_material_in_two_corners_is_refused()
    {
        await using var f = await new Fixture().InitAsync();
        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => f.CreateAsync(new BlendInput("triaxial", ["Cobalt Carbonate", "cobalt carbonate", "Copper Carbonate"], 6, 5)));
        Assert.Contains("blend.materials", ((Dictionary<string, string[]>)ex.Extensions["errors"]!).Keys);
    }

    [Fact]
    public async Task A_quadriaxial_of_five_by_five_gives_twenty_five_cups_with_the_centre_a_quarter_of_each()
    {
        await using var f = await new Fixture().InitAsync();
        var e = await f.CreateAsync(new BlendInput("quadriaxial", ["Cobalt Carbonate", "Red Iron Oxide", "Copper Carbonate", "Chrome Oxide"], 6, 5));
        Assert.Equal(("quadriaxial", 25, 5), (e.Kind, e.Blend!.Cups.Count, e.Blend.Size));
        Assert.Equal([1.5, 1.5, 1.5, 1.5], e.Blend.Cups[12].Materials.Select(m => m.Percent));
        Assert.Equal("P2-B1-25", e.Blend.Cups[24].RecipeCode);
    }

    [Fact]
    public async Task The_design_can_change_until_a_cup_is_mixed_and_its_own_old_recipes_are_deleted()
    {
        await using var f = await new Fixture().InitAsync();
        var e = await f.TriaxialAsync(rows: 3);
        Assert.Equal("P2-B1-6", e.Blend!.Cups[5].RecipeCode);
        e = await f.Experiments.UpdateAsync(e.Id, new UpdateExperimentRequest(null, null, null, null, null, Blend: new BlendInput("triaxial", Fixture.Three, 3, 4)),
            CancellationToken.None, f.Admin.Id);
        Assert.Equal((10, 3d), (e.Blend!.Cups.Count, e.Blend.TotalPercent));
        Assert.Equal("P2-B1-7", e.Blend.Cups[0].RecipeCode); // old codes stay taken
        Assert.Equal(6, await f.Db.Recipes.CountAsync(r => r.DeletedAt != null));

        await f.Experiments.MixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None);
        Assert.Equal("blend_started", await CodeOf(f.Experiments.UpdateAsync(e.Id,
            new UpdateExperimentRequest(null, null, null, null, null, Blend: new BlendInput("triaxial", Fixture.Three, 6, 4)), CancellationToken.None, f.Admin.Id)));
        // A new name is still fine.
        Assert.Equal("Copper corner test", (await f.Experiments.UpdateAsync(e.Id, new UpdateExperimentRequest("Copper corner test", null, null, null, null), CancellationToken.None)).Name);
        Assert.Equal("validation_error", await CodeOf(f.Experiments.UpdateAsync(e.Id, new UpdateExperimentRequest(null, [new ExperimentStageInput("Chrome Oxide", null, 1, 1, null, null)], null, null, null), CancellationToken.None)));
    }

    private static readonly BlendStageInput[] TwoStages = [new("Titanium Dioxide", 2), new("Rutile", 1)];

    [Fact]
    public async Task Later_stages_add_a_fixed_amount_to_every_cup_with_a_code_for_every_cup_at_every_stage()
    {
        await using var f = await new Fixture().InitAsync();
        var e = await f.CreateAsync(new BlendInput("triaxial", Fixture.Three, 6, 4, TwoStages));
        Assert.Equal((10, 30, 30), (e.Blend!.Cups.Count, e.Progress.StepsTotal, e.Progress.Recipes));
        Assert.Equal([(2, "Titanium Dioxide", 2.0, 0), (3, "Rutile", 1.0, 0)], e.Blend.Stages!.Select(s => (s.Number, s.Material, s.Percent, s.Mixed)));
        // Codes stage by stage: stage 1 is 1–10, stage 2 11–20, stage 3 21–30.
        Assert.Equal("P2-B1-1", e.Blend.Cups[0].RecipeCode);
        Assert.Equal(["P2-B1-11", "P2-B1-21"], e.Blend.Cups[0].Stages!.Select(s => s.RecipeCode));
        Assert.Equal("P2-B1-30", e.Blend.Cups[9].Stages![1].RecipeCode);
        Assert.Equal("B1 + 6% Cobalt Carbonate + 2% Titanium Dioxide", e.Blend.Cups[0].Stages![0].RecipeName);
        Assert.Equal("B1 + 6% Cobalt Carbonate + 2% Titanium Dioxide + 1% Rutile", e.Blend.Cups[0].Stages![1].RecipeName);

        // Stage 2's grams come from the glaze left after stage 1's dip: 166 g, 15 g dipped (3 tiles), so 2% of 90.96 g dry.
        Assert.Equal(1.82, e.Blend.Cups[0].Stages![0].AddGrams);

        // A stage needs the one before it in that cup.
        Assert.Equal("stage_before_open", await CodeOf(f.Experiments.MixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None, stage: 2)));
        e = await f.Experiments.MixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None);
        e = await f.Experiments.MixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None, stage: 2);
        Assert.NotNull(e.Blend!.Cups[0].Stages![0].MixedAt);
        Assert.Equal((2, 1), (e.Progress.StepsDone, e.Blend.Stages![0].Mixed));
        var stage2Recipe = e.Blend.Cups[0].Stages![0].RecipeId;
        Assert.Equal(3, await f.Db.TileTasks.CountAsync(t => t.RecipeId == stage2Recipe));
        // Stage 3 now works from what is left after stage 2's dip.
        Assert.True(e.Blend.Cups[0].Stages![1].AddGrams < 0.91);

        // Stage 1 can't be taken back under a mixed stage 2; stage 2 can, and the cup is as it was.
        Assert.Equal("stage_after_mixed", await CodeOf(f.Experiments.UnmixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None)));
        e = await f.Experiments.UnmixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None, stage: 2);
        Assert.Null(e.Blend!.Cups[0].Stages![0].MixedAt);
        Assert.Equal(1.82, e.Blend.Cups[0].Stages![0].AddGrams);

        // Every cup at every stage: finished.
        foreach (var stage in new[] { 1, 2, 3 })
            foreach (var n in Enumerable.Range(1, 10)) e = await f.Experiments.MixCupAsync(e.Id, n, f.Emily.Id, false, CancellationToken.None, stage);
        Assert.True(e.Finished);
        Assert.Equal(90, e.Progress.Tiles);
    }

    [Fact]
    public async Task A_later_stage_of_a_corner_colorant_adds_to_it_and_a_mix_already_made_keeps_its_one_code()
    {
        await using var f = await new Fixture().InitAsync();
        // +1% cobalt: cup 1 (6% cobalt) becomes 7%; and since 3 rows step by 3%, no other cup matches it.
        var e = await f.CreateAsync(new BlendInput("triaxial", Fixture.Three, 6, 3, [new BlendStageInput("cobalt carbonate", 1)]));
        Assert.Equal("B1 + 7% Cobalt Carbonate", e.Blend!.Cups[0].Stages![0].RecipeName);
        Assert.Equal(12, await f.Db.Recipes.CountAsync());
        // A stage adding 3% copper to the 3%/3% cobalt-copper cup makes 3% cobalt + 6% copper; the bottom right corner is 6% copper on its own, so they differ.
        Assert.Equal(12, e.Progress.Recipes);
    }

    [Fact]
    public async Task Stages_can_be_added_after_cups_are_mixed_but_a_mixed_stage_stays_as_it_is()
    {
        await using var f = await new Fixture().InitAsync();
        var e = await f.TriaxialAsync(rows: 3);
        e = await f.Experiments.MixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None);
        // Adding a stage 2 keeps stage 1 (and cup 1's mix); its six new codes follow.
        e = await f.Experiments.UpdateAsync(e.Id, new UpdateExperimentRequest(null, null, null, null, null, Blend: new BlendInput("triaxial", Fixture.Three, 6, 3, [new BlendStageInput("Titanium Dioxide", 2)])),
            CancellationToken.None, f.Admin.Id);
        Assert.NotNull(e.Blend!.Cups[0].MixedAt);
        Assert.Equal("P2-B1-1", e.Blend.Cups[0].RecipeCode);
        Assert.Equal(Enumerable.Range(7, 6).Select(n => $"P2-B1-{n}"), e.Blend.Cups.Select(c => c.Stages![0].RecipeCode));
        // Changing stage 1 now is refused; changing stage 2 isn't, until it is mixed.
        Assert.Equal("blend_started", await CodeOf(f.Experiments.UpdateAsync(e.Id,
            new UpdateExperimentRequest(null, null, null, null, null, Blend: new BlendInput("triaxial", Fixture.Three, 5, 3)), CancellationToken.None, f.Admin.Id)));
        e = await f.Experiments.UpdateAsync(e.Id, new UpdateExperimentRequest(null, null, null, null, null, Blend: new BlendInput("triaxial", Fixture.Three, 6, 3, [new BlendStageInput("Rutile", 1)])),
            CancellationToken.None, f.Admin.Id);
        Assert.Equal("P2-B1-13", e.Blend!.Cups[0].Stages![0].RecipeCode);
        Assert.Equal(6, await f.Db.Recipes.CountAsync(r => r.DeletedAt != null));
    }

    [Fact]
    public async Task A_later_stage_needs_a_colorant_and_an_amount()
    {
        await using var f = await new Fixture().InitAsync();
        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => f.CreateAsync(new BlendInput("triaxial", Fixture.Three, 6, 4, [new BlendStageInput("Rutile", 0)])));
        Assert.Contains("blend.stages[0]", ((Dictionary<string, string[]>)ex.Extensions["errors"]!).Keys);
        ex = await Assert.ThrowsAsync<ApiProblemException>(() => f.CreateAsync(new BlendInput("triaxial", Fixture.Three, 6, 4, [new BlendStageInput(" ", 2)])));
        Assert.Contains("blend.stages[0]", ((Dictionary<string, string[]>)ex.Extensions["errors"]!).Keys);
    }

    private static readonly string[] BaseThree = ["Silica", "Kaolin", "Custer Feldspar"];

    [Fact]
    public async Task Base_materials_sharing_part_of_the_glaze_make_the_base_plus_their_grams_per_100_g_of_base()
    {
        await using var f = await new Fixture().InitAsync();
        // The three materials share 20% of the glaze; the base keeps its own proportions in the other 80%.
        var e = await f.CreateAsync(new BlendInput("triaxial", BaseThree, 20, 3, Applies: "materials"));
        Assert.Equal(("materials", false), (e.Blend!.Applies, e.Blend.WholeGlaze));
        // Top corner: all 20% silica, which is 25 g on 100 g of base (20 of 100 over 80 of 100).
        var top = e.Blend.Cups[0];
        Assert.Equal(("Silica", 20d, 25d), (top.Materials[0].Material, top.Materials[0].Percent, top.Materials[0].Grams));
        Assert.Equal("B1 80% + 20% Silica", top.RecipeName);
        var recipe = await f.Db.Recipes.AsNoTracking().SingleAsync(r => r.Id == top.RecipeId);
        Assert.Contains("\"amount\":25", recipe.AdditionsJson);
        Assert.False(LabCodeService.IsWholeGlaze(recipe.RecipeJson));
        // The base's own silica and the corner's go together in the full recipe: 30 + 25 parts silica, 70 kaolin.
        Assert.Contains("\"rawName\":\"Silica\",\"amount\":55", recipe.RecipeJson);
    }

    [Fact]
    public async Task Base_materials_at_100_percent_are_the_whole_glaze_with_none_of_the_base()
    {
        await using var f = await new Fixture().InitAsync();
        var e = await f.CreateAsync(new BlendInput("triaxial", BaseThree, 100, 3, Applies: "materials"));
        Assert.True(e.Blend!.WholeGlaze);
        var top = e.Blend.Cups[0];
        Assert.Equal(("100% Silica", 100d), (top.RecipeName, top.Materials[0].Grams)); // 100 g of silica, no base
        var middle = e.Blend.Cups[4]; // row 3 middle: half kaolin, half feldspar
        Assert.Equal("50% Kaolin + 50% Custer Feldspar", middle.RecipeName);
        var recipe = await f.Db.Recipes.AsNoTracking().SingleAsync(r => r.Id == top.RecipeId);
        Assert.True(LabCodeService.IsWholeGlaze(recipe.RecipeJson));
        Assert.DoesNotContain("Kaolin", recipe.RecipeJson.Split("\"full\"")[1]); // the base's kaolin isn't in it

        // A colorant blend reusing the same names is a different mix: no reuse across the two.
        var colorant = await f.CreateAsync(new BlendInput("triaxial", BaseThree, 100, 3));
        Assert.All(colorant.Blend!.Cups, c => Assert.False(c.Reused));
        // Mixed: 100 g of materials and 60 g of water, nothing else.
        e = await f.Experiments.MixCupAsync(e.Id, 1, f.Emily.Id, false, CancellationToken.None);
        Assert.NotNull(e.Blend!.Cups[0].MixedAt);
    }

    [Fact]
    public async Task A_base_materials_blend_has_no_colorant_stages()
    {
        await using var f = await new Fixture().InitAsync();
        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => f.CreateAsync(new BlendInput("triaxial", BaseThree, 20, 3, [new BlendStageInput("Rutile", 1)], "materials")));
        Assert.Contains("blend.stages", ((Dictionary<string, string[]>)ex.Extensions["errors"]!).Keys);
        ex = await Assert.ThrowsAsync<ApiProblemException>(() => f.CreateAsync(new BlendInput("triaxial", BaseThree, 20, 3, Applies: "glazes")));
        Assert.Contains("blend.applies", ((Dictionary<string, string[]>)ex.Extensions["errors"]!).Keys);
    }
}
