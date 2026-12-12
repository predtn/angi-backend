using ANGI.Application.Common.Interfaces.Repositories.Agent;
using ANGI.Application.Common.Interfaces.Services;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Intake;
using ANGI.Application.Services.Agent;
using ANGI.Application.Services.Agent.Places;
using FluentAssertions;
using Moq;

namespace ANGI.UnitTests.Application.Services.Agent.Places;

/// <summary>Verifies AgentPlaceResolver locates places from catalog addresses first and trusts a map answer only when its name matches.</summary>
public sealed class AgentPlaceResolverTests
{
    private static readonly string[] Provinces = ["Hà Nội"];

    // TEST-01: A province named without its administrative prefix is the catalog province ("Hà Nội" is "Thành phố Hà Nội"); a province not in the catalog is not.
    /// <summary>A short name such as "Hà Nội" is within the alias limit, so it is never answered with "ANGI chưa có nhà hàng ở Hà Nội".</summary>
    [Theory]
    [InlineData("Hà Nội", true)]
    [InlineData("thành phố Hà Nội", true)]
    [InlineData("TP Hà Nội", true)]
    [InlineData("Hà Nam", false)]
    [InlineData("Hoàn Kiếm", false)]
    public void IsProvince_NameWithoutPrefix_IsTheCatalogProvince(string place, bool expected) =>
        AgentPlaceResolver.IsProvince(place, ["Thành phố Hà Nội", "Tỉnh Lào Cai"]).Should().Be(expected);

    // TEST-02: The reported itinerary resolves without asking for the province; districts come from addresses, the landmark from the official name the model gave in parts, and the far place from the map; each is a point searched within PointRadiusKm, never widened.
    /// <summary>Ensures the failed test message now yields a place for each day, the map being called only for the names addresses cannot answer.</summary>
    [Fact]
    public async Task LocateAsync_ReportedItinerary_ResolvesEachDay()
    {
        // STEP-01: Mock IPlaceSearchService; stub search.SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync("Hòa Lạc, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Hoa Lac", "Hà Nội, Việt Nam", "locality", 21.0445m, 105.50493m)]);
        search.Setup(x => x.SearchAsync("lăng bác, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Hàng Bạc", "Hoàn Kiếm, Hà Nội, Việt Nam", "neighborhood", 21.0341m, 105.8530m)]);
        search.Setup(x => x.SearchAsync("Lăng Chủ tịch Hồ Chí Minh, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Lăng Chủ Tịch Hồ Chí Minh", "1 Hùng Vương, Hà Nội", "poi", 21.0368m, 105.8347m)]);
        AgentLocateStop[] stops = [new([1], "Hoàn kiếm"), new([2], "lăng bác", "landmark", ["Lăng Chủ tịch Hồ Chí Minh", "Ba Đình"]), new([3], "Hòa Lạc")];

        // STEP-02: Locate the stops; assert trip.Province is the expected text, trip.Unresolved is empty, trip.LastDay is 3 and 6 more.
        var trip = await Resolver(search.Object).LocateAsync(null, stops, new AgentState(), Provinces, default);

        trip!.Province.Should().Be("Hà Nội");
        trip.Unresolved.Should().BeEmpty();
        trip.LastDay.Should().Be(3);
        trip.DayAreas.Select(area => area.Label).Should().Equal("Hoàn Kiếm", "Lăng Bác", "Hòa Lạc");
        trip.DayAreas[0].Latitude.Should().Be(21.03m);
        trip.DayAreas[0].RadiusKm.Should().Be(AgentPlaceResolver.PointRadiusKm);
        trip.DayAreas[1].Latitude.Should().Be(21.0368m, "the landmark uses the map's point for its official name, not the neighbourhood its popular name resembles");
        trip.DayAreas[1].Longitude.Should().Be(105.8347m);
        trip.DayAreas[2].RadiusKm.Should().Be(AgentPlaceResolver.PointRadiusKm, "a place with few restaurants is never widened; a plan there is refused instead");
        // STEP-03: Verify the district found in addresses never reached the map.
        search.Verify(x => x.SearchAsync(It.Is<string>(query => query.StartsWith("Hoàn")), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-03: "Công viên Yên Sở": the map has no such park, only parks with other names and the ward "Yên Sở", so the park is located at
    // the ward; a business that only borrows the rest of the name ("Yên Sở Plaza") is not taken.
    /// <summary>A park named after its ward is found through the ward.</summary>
    [Theory]
    [InlineData("locality", "Yên Sở", true)]
    [InlineData("poi", "Yên Sở Plaza", false)]
    public async Task LocateAsync_ParkNamedAfterWard_IsTheWard(string type, string name, bool located)
    {
        // STEP-01: Prepare search and stub SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync("Công viên Yên Sở, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Công Viên Văn Hóa Thông Tin Yên Sở", "Yên Sở, Hà Nội", "poi", 21.043m, 105.680m),
                new AgentPlaceCandidate("Yên Sở", "Hà Nội, Việt Nam", "locality", 20.9638m, 105.8687m)]);
        search.Setup(x => x.SearchAsync("Yên Sở, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate(name, "Hà Nội, Việt Nam", type, 20.9638m, 105.8687m)]);

        // STEP-02: Run the step and keep trip.
        var trip = await Locate(Resolver(search.Object), "Hà Nội", (1, "Công viên Yên Sở"));

        // STEP-03: Assert the outcome in each case.
        if (located)
        {
            trip!.DayAreas.Should().ContainSingle().Which.Label.Should().Be("Công Viên Yên Sở");
            trip.DayAreas[0].Latitude.Should().Be(20.9638m);
        }
        else trip!.Unresolved.Should().Equal("Công viên Yên Sở");
    }

    // TEST-04: A map answer that only looks similar is refused; covers the real "Lăng Bác" style mismatch, the city returned for nonsense, no result and an unavailable service.
    /// <summary>Ensures a confident wrong map answer never moves a day to the wrong place; the place is reported instead.</summary>
    [Theory]
    [InlineData("poi", "Làng cổ Times Biên City")]
    [InlineData("place", "Times City")]
    [InlineData("poi", null)]
    public async Task LocateAsync_MapAnswerNotMatchingTheName_IsUnresolved(string type, string? name)
    {
        // STEP-01: Mock IPlaceSearchService; stub search.SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(name is null ? [] : [new AgentPlaceCandidate(name, "Hà Nội", type, 21.03m, 105.85m)]);

        // STEP-02: Locate the stops; assert trip.DayAreas is empty and trip.Unresolved equals "Times City".
        var trip = await Locate(Resolver(search.Object), "Hà Nội", (1, "Times City"));

        trip!.DayAreas.Should().BeEmpty();
        trip.Unresolved.Should().Equal("Times City");
    }

    // TEST-05: The only business whose name starts with the user's phrase is that place even with a longer name;
    // the same phrase in the middle of a name is still refused.
    /// <summary>"Đại học FPT" is found as "Đại học FPT Hà Nội (Cơ sở Hòa Lạc)", far from the centre but within the largest radius.</summary>
    [Theory]
    [InlineData("Đại học FPT Hà Nội (Cơ sở Hòa Lạc)", true)]
    [InlineData("Ký túc xá gần Đại học FPT", false)]
    public async Task LocateAsync_SoleBusinessStartingWithTheName_IsTrusted(string name, bool found)
    {
        // STEP-01: Mock the map to return one business at Hoa Lac.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate(name, "high tech park, Hà Nội, Việt Nam", "poi", 21.0142m, 105.5251m)]);

        // STEP-02: Locate day 2 at "FPT University".
        var trip = await Locate(Resolver(search.Object), "Hà Nội", (2, "Đại học FPT"));

        // STEP-03: Assert the day is placed at Hoa Lac only when the name starts with the phrase.
        if (found)
        {
            trip.DayAreas.Single().DayNumber.Should().Be(2);
            trip.DayAreas.Single().Latitude.Should().Be(21.0142m);
            trip.Unresolved.Should().BeEmpty();
        }
        else
        {
            trip.DayAreas.Should().BeEmpty();
            trip.Unresolved.Should().Equal("Đại học FPT");
        }
    }

    // TEST-06: Without a map service a landmark is reported, not thrown; catalog districts still work.
    /// <summary>Ensures the feature degrades to catalog addresses when Mapbox is not configured.</summary>
    [Fact]
    public async Task LocateAsync_NoMapService_StillUsesAddresses()
    {
        // STEP-01: Locate the stops; assert trip.DayAreas.Single().Label is the expected text, trip.Unresolved equals "Times City" and trip.LastDay is 2.
        var trip = await Locate(Resolver(null), null, (1, "Cầu Giấy"), (2, "Times City"));

        trip!.DayAreas.Single().Label.Should().Be("Cầu Giấy");
        trip.Unresolved.Should().Equal("Times City");
        trip.LastDay.Should().Be(2, "a day whose place is unknown still belongs to the trip");
    }

    // TEST-07: A correctly named place with no restaurant within the largest radius is unresolved, whatever the map says.
    /// <summary>Ensures a place too far from any restaurant never produces an empty day.</summary>
    [Fact]
    public async Task LocateAsync_NoRestaurantInLargestRadius_IsUnresolved()
    {
        // STEP-01: Mock IPlaceSearchService; stub search.SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Phú Quốc", null, "locality", 10.2m, 103.96m)]);

        // STEP-02: Locate the stops; assert trip.DayAreas is empty and trip.Unresolved equals the expected text.
        var trip = await Locate(Resolver(search.Object), "Hà Nội", (1, "Phú Quốc"));

        trip!.DayAreas.Should().BeEmpty();
        trip.Unresolved.Should().Equal("Phú Quốc");
    }

    // TEST-08: Naming the province means the whole province: a trip answer stays province-wide, and a day is cleared rather than bound to the city centre.
    /// <summary>Ensures "ở Hà Nội" keeps meaning the whole city.</summary>
    [Fact]
    public async Task LocateAsync_ProvinceNamed_MeansWholeProvince()
    {
        // STEP-01: Locate the stops; assert Resolver().ReadAsync() is null, trip.WholeProvinceDays equals 1, trip.DayAreas.Single().DayNumber is 2 and 1 more.
        var trip = await Locate(Resolver(null), null, (1, "Hà Nội"), (2, "Cầu Giấy"));

        trip!.WholeProvinceDays.Should().Equal((short)1);
        trip.DayAreas.Single().DayNumber.Should().Be(2);
        trip.Province.Should().Be("Hà Nội");
    }

    // TEST-09: One area named for the whole trip is located; the province itself means no area, and a name nowhere on ANGI comes back as unresolved.
    /// <summary>The model read the place; the backend still owns where it is.</summary>
    [Fact]
    public async Task LocateAsync_TripArea_LocatesOrReportsIt()
    {
        // STEP-01: Locate an area, the province and an unknown name.
        var area = await Resolver(null).LocateAsync(new AgentLocateStop(null, "Hai bà trưng"), [], new AgentState(), Provinces, default);
        var province = await Resolver(null).LocateAsync(new AgentLocateStop(null, "Hà Nội"), [], new AgentState(), Provinces, default);
        var unknown = await Resolver(null).LocateAsync(new AgentLocateStop(null, "abcde xyz"), [], new AgentState { Province = "Hà Nội" }, Provinces, default);

        // STEP-02: Assert what each one found.
        area.TripArea!.Label.Should().Be("Hai Bà Trưng");
        area.TripArea.Province.Should().Be("Hà Nội");
        province.TripArea.Should().BeNull();
        province.Province.Should().Be("Hà Nội");
        unknown.TripArea.Should().BeNull();
        unknown.Unresolved.Should().Equal("abcde xyz");
        unknown.Province.Should().Be("Hà Nội");
    }

    // TEST-10: A name matching an address part that is not a ward is a point searched within PointRadiusKm, however few restaurants are near it.
    /// <summary>A thin area is never widened to gather more restaurants.</summary>
    [Fact]
    public async Task LocateAsync_ThinArea_KeepsThePointRadius()
    {
        // STEP-01: Locate Hoang Mai, which has 5 restaurants about 6 km from the others.
        var trip = await Locate(Resolver(null), "Hà Nội", (1, "Hoàng Mai"));

        // STEP-02: Assert the fixed point radius and no ward binding.
        trip!.DayAreas.Single().RadiusKm.Should().Be(AgentPlaceResolver.PointRadiusKm);
        trip.DayAreas.Single().Wards.Should().BeNull();
    }

    // TEST-11: Stops the model read are located day by day; a stop with no place is a day with no fixed place, the province comes from the first place known, and a place the map cannot confirm is unresolved.
    /// <summary>Replays "ngày 1 Hoàn Kiếm, ngày 2 Ba Đình, ngày 3 tự do" as the model passes it, the districts found in restaurant addresses.</summary>
    [Fact]
    public async Task LocateAsync_Stops_LocatesEachDay()
    {
        // STEP-01: Mock IPlaceSearchService with no results.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        AgentLocateStop[] stops = [new([1], "Hoàn Kiếm"), new([2], "Ba Đình"), new([3], null), new([4], "abcde xyz")];

        // STEP-02: Locate the stops.
        var trip = await Resolver(search.Object).LocateAsync(null, stops, new AgentState(), Provinces, default);

        // STEP-03: Assert the days, the open day, the province and the unresolved place.
        trip.DayAreas.Select(area => (area.DayNumber, area.Label)).Should().Equal(((short)1, "Hoàn Kiếm"), ((short)2, "Ba Đình"));
        trip.DayAreas[0].Latitude.Should().Be(21.03m);
        trip.WholeProvinceDays.Should().Equal((short)3);
        trip.Unresolved.Should().Equal("abcde xyz");
        trip.Province.Should().Be("Hà Nội");
        trip.LastDay.Should().Be(4);
    }

    // TEST-12: Locating one area leaves out the whole province, and the map is used only when the caller allows it.
    /// <summary>Ensures "đổi sang khu Hà Nội" is not treated as a smaller area inside the province.</summary>
    [Fact]
    public async Task LocateAsync_ProvinceOrUnsearchedName_ReturnsNull()
    {
        // STEP-01: Mock IPlaceSearchService.
        var search = new Mock<IPlaceSearchService>(MockBehavior.Strict);

        // STEP-02: Assert Resolver().LocateAsync() is null and Resolver().LocateAsync().Label is the expected text.
        (await Resolver(search.Object).LocateAsync("Hà Nội", "Hà Nội", true, Provinces, default)).Should().BeNull();
        (await Resolver(search.Object).LocateAsync("Times City", "Hà Nội", false, Provinces, default)).Should().BeNull();
        (await Resolver(search.Object).LocateAsync("Cầu Giấy", "Hà Nội", false, Provinces, default))!.Label.Should().Be("Cầu Giấy");
    }

    // TEST-13: A place written with its administrative word ("thị xã Sơn Tây", "quận Cầu Giấy") is located by its name when the whole
    // phrase finds nothing, as addresses and the map write it.
    /// <summary>A place written with its administrative word is located by its name.</summary>
    [Theory]
    [InlineData("quận Cầu Giấy")]
    [InlineData("thị xã Cầu Giấy")]
    public async Task LocateAsync_AdministrativeWord_LocatesTheName(string place)
    {
        // STEP-01: Prepare search.
        var search = new Mock<IPlaceSearchService>(MockBehavior.Strict);

        // STEP-02: Assert the result of Resolver.
        (await Resolver(search.Object).LocateAsync(place, "Hà Nội", false, Provinces, default))!.Label.Should().Be("Cầu Giấy");
    }

    // TEST-14: A province or city the model read as one (kind=province) is never located inside the trip's province, even though the map offers a business with that name;
    // the model, not a backend list of names, says it is a province. Covers accents, no accents and a "thành phố" prefix.
    /// <summary>Reproduces "Đà Nẵng, Hà Nội" returning a Hà Nội place, which would have planned the day in the wrong city.</summary>
    [Theory]
    [InlineData("Đà Nẵng")]
    [InlineData("da nang")]
    [InlineData("Phú Quốc")]
    [InlineData("Huế")]
    [InlineData("thành phố Hồ Chí Minh")]
    public async Task LocateAsync_PlaceOutsideCatalog_IsUnresolvedWithoutMapRequest(string place)
    {
        // STEP-01: Mock IPlaceSearchService.
        var search = new Mock<IPlaceSearchService>(MockBehavior.Strict);

        // STEP-02: Locate the stops; assert trip.DayAreas is empty and trip.Unresolved equals place.
        var trip = await Locate(Resolver(search.Object), "Hà Nội", "province", place);

        trip!.DayAreas.Should().BeEmpty();
        trip.Unresolved.Should().Equal(place);
    }

    // TEST-15: A street named after another city stays a street here, with or without its name in an address; the map still answers when addresses do not.
    /// <summary>Ensures blocking "Huế" does not block "phố Huế", a real Hà Nội street.</summary>
    [Fact]
    public async Task LocateAsync_StreetNamedAfterCity_IsStillAPlace()
    {
        // STEP-01: Mock IPlaceSearchService; stub search.SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync("phố Huế, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Phố Huế", "Hai Bà Trưng, Hà Nội", "street", 21.015m, 105.851m)]);

        // STEP-02: Read mapped from the response and 2 more; assert mapped.DayAreas.Single().Label is the expected text and 2 more.
        var mapped = await Locate(Resolver(search.Object), "Hà Nội", (1, "phố Huế"));
        var addressed = await Locate(Resolver(null), "Hà Nội", (1, "phố Hàng Bạc"));
        var bareStreet = await Locate(Resolver(null), "Hà Nội", (1, "đường Xuân Thủy"));

        mapped!.DayAreas.Single().Label.Should().Be("Phố Huế");
        addressed!.DayAreas.Single().Latitude.Should().Be(21.03m);
        bareStreet!.DayAreas.Single().Longitude.Should().Be(105.79m);
    }

    // TEST-16: A place only the map knows resolves whatever its position in the itinerary and without a stated province; covers it first, and alone.
    /// <summary>Reproduces "Ngày 1 đi Hòa Lạc, ngày 2 đi Văn Miếu", where the first stop was searched across the whole country and lost.</summary>
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task LocateAsync_MapPlaceFirst_IsSearchedInCatalogProvince(bool secondStop, int areas)
    {
        // STEP-01: Mock IPlaceSearchService; stub search.SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync("Hòa Lạc, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Hoa Lac", "Hà Nội, Việt Nam", "locality", 21.0445m, 105.50493m)]);

        // STEP-02: Locate the stops; assert trip.DayAreas has areas item(s), trip.DayAreas[0].Label is the expected text and 2 more.
        var trip = secondStop ? await Locate(Resolver(search.Object), null, (1, "Hòa Lạc"), (2, "Cầu Giấy")) : await Locate(Resolver(search.Object), null, (1, "Hòa Lạc"));

        trip!.DayAreas.Should().HaveCount(areas);
        trip.DayAreas[0].Label.Should().Be("Hòa Lạc");
        trip.Province.Should().Be("Hà Nội");
        trip.Unresolved.Should().BeEmpty();
    }

    // TEST-17: A business that only carries the phrase in its name proves nothing; covers one business, scattered businesses, and a phrase found only in an address.
    /// <summary>Reproduces "Hồ Gươm Plaza" in Hà Đông and "1001 tủ đồ" read as "Tự Do": the place is reported instead of moving the day to the wrong district.</summary>
    [Theory]
    [InlineData("one-business")]
    [InlineData("scattered")]
    [InlineData("address-only")]
    public async Task LocateAsync_WeakMapEvidence_IsUnresolved(string area)
    {
        // STEP-01: Define helper Business and derive candidates from the expected value.
        AgentPlaceCandidate Business(string name, decimal latitude, string? address = null) => new(name, address, "poi", latitude, 105.80m);
        AgentPlaceCandidate[] candidates = area switch
        {
            "one-business" => [Business("Thủy Tiên Plaza", 20.98m)],
            "scattered" => [Business("Thủy Tiên Plaza", 20.98m), Business("Cafe Thủy Tiên", 21.03m), Business("Khách sạn Thủy Tiên", 21.08m)],
            _ => [Business("Garage Sale", 21.03m, "12 Thủy Tiên, Hà Nội")]
        };
        // STEP-02: Mock IPlaceSearchService; stub search.SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>())).ReturnsAsync(candidates);

        // STEP-03: Locate the stops; assert trip.DayAreas is empty and trip.Unresolved equals the expected text.
        var trip = await Locate(Resolver(search.Object), "Hà Nội", (1, "Thủy Tiên"));

        trip!.DayAreas.Should().BeEmpty();
        trip.Unresolved.Should().Equal("Thủy Tiên");
    }

    // TEST-18: Strong map evidence is used; covers an area type, a business named exactly that, and most businesses sitting together, whose middle becomes the place.
    /// <summary>Keeps "Times City", "Đại học Bách Khoa" and "Hòa Lạc" working under the stricter rule.</summary>
    [Theory]
    [InlineData("area", 21.0)]
    [InlineData("exact", 21.0)]
    [InlineData("cluster", 21.001)]
    public async Task LocateAsync_StrongMapEvidence_IsUsed(string area, double latitude)
    {
        // STEP-01: Define helper Business and derive candidates from the expected value.
        AgentPlaceCandidate Business(string name, decimal lat) => new(name, null, "poi", lat, 105.86m);
        AgentPlaceCandidate[] candidates = area switch
        {
            "area" => [new("Thuy Tien", "Hà Nội", "locality", 21.0m, 105.86m)],
            "exact" => [Business("Thủy Tiên Hà Nội", 21.0m)],
            _ => [Business("Shop Thủy Tiên", 21.0m), Business("Spa Thủy Tiên", 21.001m), Business("Căn hộ Thủy Tiên", 21.002m), Business("Taxi Thủy Tiên", 20.7m)]
        };
        // STEP-02: Mock IPlaceSearchService; stub search.SearchAsync.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>())).ReturnsAsync(candidates);

        // STEP-03: Locate the stops; assert trip.DayAreas.Single().Latitude is latitude.
        var trip = await Locate(Resolver(search.Object), "Hà Nội", (1, "Thủy Tiên"));

        trip!.DayAreas.Single().Latitude.Should().Be((decimal)latitude);
    }

    // TEST-19: No landmark has a fixed position in code: a popular name the map misreads is placed by the official name the model gave first in parts,
    // and without parts it stays unresolved rather than taking a business that borrows the name.
    /// <summary>Ensures Hồ Gươm is at the lake through the model's official name, never at "Hồ Gươm Plaza" in Hà Đông.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocateAsync_PopularLandmarkName_PlacedByOfficialNameInParts(bool withParts)
    {
        // STEP-01: Stub the map: the popular name only finds a business borrowing it, the official name finds the lake.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync("Hồ Gươm, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Hồ Gươm Plaza", "110 Trần Phú, Hà Đông, Hà Nội", "poi", 20.9800m, 105.7900m)]);
        search.Setup(x => x.SearchAsync("Hồ Hoàn Kiếm, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Hồ Hoàn Kiếm", "Đinh Tiên Hoàng, Hà Nội", "poi", 21.0287m, 105.8524m)]);
        string[]? parts = withParts ? ["Hồ Hoàn Kiếm", "Hoàn Kiếm"] : null;

        // STEP-02: Locate the stop.
        var trip = await Resolver(search.Object).LocateAsync(null, [new AgentLocateStop([1], "Hồ Gươm", "landmark", parts)], new AgentState { Province = "Hà Nội" }, Provinces, default);

        // STEP-03: Assert the lake with parts and an unresolved place without them.
        if (withParts) trip.DayAreas.Single().Latitude.Should().Be(21.0287m);
        else trip.Unresolved.Should().Equal("Hồ Gươm");
    }

    // TEST-20: A free day is the whole province and still counts as a day of the trip; covers several wordings.
    /// <summary>Replays "Ngày 3 : Tôi đi tự do", which used to bind the day to an unrelated point.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("tự do")]
    [InlineData("chưa biết")]
    [InlineData("tùy ý")]
    public async Task LocateAsync_FreeDay_IsWholeProvince(string? place)
    {
        // STEP-01: Mock IPlaceSearchService.
        var search = new Mock<IPlaceSearchService>(MockBehavior.Strict);

        // STEP-02: Locate the stops; assert trip.WholeProvinceDays equals 2, trip.DayAreas.Single().DayNumber is 1, trip.Unresolved is empty and 1 more.
        var trip = await Locate(Resolver(search.Object), "Hà Nội", (1, "Cầu Giấy"), (2, place));

        trip!.WholeProvinceDays.Should().Equal((short)2);
        trip.DayAreas.Single().DayNumber.Should().Be(1);
        trip.Unresolved.Should().BeEmpty();
        trip.LastDay.Should().Be(2);
    }

    // TEST-21: The district of the nearest restaurant is reported so a wrong location shows; it is left out when it repeats the name or the search is wide.
    /// <summary>Ensures "Hồ Gươm (khu Hà Đông)" would have been visible before any dish was chosen.</summary>
    [Fact]
    public async Task LocateAsync_District_ShownOnlyWhenItAddsSomething()
    {
        // STEP-01: Read street from the response and 1 more; assert street.DayAreas.Single().District is the expected text and 1 more.
        var street = await Locate(Resolver(null), "Hà Nội", (1, "Đội Cấn"));
        var district = await Locate(Resolver(null), "Hà Nội", (1, "Hoàn Kiếm"));

        street!.DayAreas.Single().District.Should().Be("Ba Đình");
        district!.DayAreas.Single().District.Should().BeNull();
    }

    // TEST-22: A zone the model read as several places becomes one area of several circles; a restaurant in any of them is inside, one between them is not.
    /// <summary>"Trung tâm" read as Hoàn Kiếm and Cầu Giấy searches both, never the middle; the model, not the backend, decided which places the zone holds.</summary>
    [Fact]
    public async Task LocateAsync_Zone_IsEveryLocatedPlace()
    {
        // STEP-01: Locate a whole-trip zone of two districts and an unknown name, with no map service.
        var trip = await Resolver(null).LocateAsync(new AgentLocateStop(null, "trung tâm", "zone", ["Hoàn Kiếm", "Cầu Giấy", "abcde xyz"]), [], new AgentState { Province = "Hà Nội" }, Provinces, default);

        // STEP-02: Assert the zone holds both districts, reports the unknown name and is not an unresolved single place.
        trip.TripArea!.Zone!.Select(circle => circle.Label).Should().Equal("Hoàn Kiếm", "Cầu Giấy");
        trip.TripArea.Zone.Should().OnlyContain(circle => circle.RadiusKm <= AgentPlaceResolver.ZonePartKm);
        trip.Unresolved.Should().BeEmpty();
        trip.Zones!.Single().Should().Match<AgentZoneReport>(x => x.SearchScope == "zone" && x.Missed.SequenceEqual(new[] { "abcde xyz" }));

        // STEP-03: Apply it; assert the stored area holds both circles and leaves out the point between them.
        var state = AgentPlaceResolver.Apply(new AgentState { Province = "Hà Nội" }, trip);
        var area = AgentScopedPlanning.Area(state, 1)!;
        area.Contains(21.03m, 105.85m).Should().BeTrue("Hoàn Kiếm is in the zone");
        area.Contains(21.03m, 105.79m).Should().BeTrue("Cầu Giấy is in the zone");
        area.Contains(21.03m, 105.82m).Should().BeFalse("the zone is its places, not one circle around them");
    }

    // TEST-23: When no place of a zone is found the province named with it stays, so the trip searches the whole province instead of asking where again.
    /// <summary>"Nội đô Hà Nội" on the first message used to drop Hà Nội along with the zone.</summary>
    [Theory]
    [InlineData("zone")]
    [InlineData(null)]
    public async Task LocateAsync_AreaNotFound_KeepsTheProvinceItNamed(string? kind)
    {
        // STEP-01: Locate an unknown area that names the province, on a state with no province yet.
        var trip = await Resolver(null).LocateAsync(new AgentLocateStop(null, "nội đô Hà Nội", kind, kind is null ? null : ["abcde xyz"]), [], new AgentState(), Provinces, default);

        // STEP-02: Assert the province is kept and nothing was located.
        trip.Province.Should().Be("Hà Nội");
        trip.TripArea.Should().BeNull();
        if (kind is null) trip.Unresolved.Should().Equal("nội đô Hà Nội");
        else trip.Zones!.Single().SearchScope.Should().Be("province");
    }

    // TEST-24: A zone named for some days of an itinerary is stored on those days with all its circles, and the note says the day is in that zone.
    /// <summary>"Ngày 2 ăn ở khu trung tâm" searches each place of the zone on day 2 only.</summary>
    [Fact]
    public async Task LocateAsync_ZoneStop_StoresTheDayWithItsCircles()
    {
        // STEP-01: Locate day 1 in Cau Giay and day 2 in a zone of two districts.
        var trip = await Resolver(null).LocateAsync(null, [new AgentLocateStop([1], "Cầu Giấy"), new AgentLocateStop([2], "trung tâm", "zone", ["Hoàn Kiếm", "Ba Đình"])],
            new AgentState { Province = "Hà Nội" }, Provinces, default);
        var state = AgentPlaceResolver.Apply(new AgentState { Province = "Hà Nội" }, trip);

        // STEP-02: Assert day 2 holds both circles and day 1 a single one.
        state.DayAreas!.Single(x => x.DayNumber == 2).Zone!.Length.Should().Be(2);
        state.DayAreas!.Single(x => x.DayNumber == 1).Zone.Should().BeNull();
        AgentScopedPlanning.Area(state, 2)!.Contains(21.04m, 105.83m).Should().BeTrue("Ba Đình is part of day 2");
        AgentPlaceResolver.Describe(state.DayAreas!.Single(x => x.DayNumber == 2)).Should().Be("ngày 2 trong khu Trung Tâm");
    }

    // TEST-25: A ward stored apart from the street is found without the map, as production addresses hold only the street.
    /// <summary>"Kim Liên" matches restaurants whose address is "Phố Hoàng Cầu" and whose ward is "Phường Kim Liên".</summary>
    [Fact]
    public async Task LocateAsync_WardStoredApart_IsFoundWithoutTheMap()
    {
        // STEP-01: Build a catalog with street-only addresses and a ward field, and a map that must not be called.
        var places = Enumerable.Range(0, 25).Select(_ => new AgentCatalogPlace("Thành phố Hà Nội", "Phố Lương Định Của", 21.0076m, 105.8348m, "Phường Kim Liên")).ToArray();
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetPublicPlacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(places);
        var resolver = new AgentPlaceResolver(catalog.Object, new Mock<IPlaceSearchService>(MockBehavior.Strict).Object);

        // STEP-02: Locate day 1 at Kim Lien.
        var trip = await resolver.LocateAsync(null, [new AgentLocateStop([1], "Kim Liên")], new AgentState { Province = "Thành phố Hà Nội" }, ["Thành phố Hà Nội"], default);

        // STEP-03: Assert it was located at the restaurants of that ward.
        trip.DayAreas.Single().Latitude.Should().Be(21.0076m);
    }

    // TEST-26: A street the model recognized is asked to the map as a street first, so a name starting like an administrative word is not read as a commune.
    /// <summary>The map answers "Xã Đàn, Hà Nội" with communes, and "Phố Xã Đàn, Hà Nội" with the street.</summary>
    [Fact]
    public async Task LocateAsync_StreetKind_AsksTheMapForTheStreet()
    {
        // STEP-01: Mock the map: the plain name gives an unrelated business, the street form gives the street.
        var search = new Mock<IPlaceSearchService>();
        search.Setup(x => x.SearchAsync("Xã Đàn, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("số 4 xã đan phượng", "Hà Nội", "poi", 21.08m, 105.66m)]);
        search.Setup(x => x.SearchAsync("Phố Xã Đàn, Hà Nội", It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Phố Xã Đàn", "Phương Liên, Kim Liên, Hà Nội, Việt Nam", "street", 21.0125m, 105.8355m)]);

        // STEP-02: Locate the street read as a street, and the same name with no kind.
        var street = await Locate(Resolver(search.Object), "Hà Nội", "street", "Xã Đàn");
        var plain = await Locate(Resolver(search.Object), "Hà Nội", null, "Xã Đàn");

        // STEP-03: Assert only the street reading finds it.
        street.DayAreas.Single().Latitude.Should().Be(21.0125m);
        plain.Unresolved.Should().Equal("Xã Đàn");
    }

    // TEST-27: The full province name is dropped from the end of a place too, so "Cầu Giấy Hà Nội" in "Thành phố Hà Nội" is looked up as "Cầu Giấy".
    /// <summary>Production names the province "Thành phố Hà Nội"; only the exact full spelling was dropped before.</summary>
    [Fact]
    public async Task LocateAsync_PlaceEndingWithShortProvince_IsFoundInFullProvince()
    {
        // STEP-01: Locate "Cau Giay, Hanoi" on a trip in "Hanoi City", with no map service.
        var trip = await Resolver(null).LocateAsync(null, [new AgentLocateStop([1], "Cầu Giấy Hà Nội")], new AgentState { Province = "Thành phố Hà Nội" }, ["Thành phố Hà Nội"], default);

        // STEP-02: Assert it was located at Cau Giay.
        trip.DayAreas.Single().Longitude.Should().Be(105.79m);
    }

    // TEST-28: A new place that is not found drops the earlier one, so the search is the whole province the note promises, not the old place in silence;
    // a point picked by GPS is the user's own and stays.
    /// <summary>Moving to an area with no data never returns the previous area's dishes.</summary>
    [Theory]
    [InlineData("pinned", false)]
    [InlineData("gps", true)]
    public async Task Apply_NewPlaceNotFound_DropsTheEarlierNamedPlace(string originMode, bool originKept)
    {
        // STEP-01: A trip around Cau Giay (named, or a GPS point there) with day 2 at Hoan Kiem.
        var state = new AgentState { Province = "Hà Nội", NumDays = 2, OriginMode = originMode, OriginLatitude = 21.03m, OriginLongitude = 105.79m, RadiusKm = 3m,
            OriginLabel = originMode == "pinned" ? "Cầu Giấy" : null, NamedAreaLabel = originMode == "pinned" ? "Cầu Giấy" : null,
            DayAreas = [new AgentDayArea(2, "Hoàn Kiếm", 21.03m, 105.85m, 3m)] };

        // STEP-02: The user moves day 2, then the whole trip, to places ANGI cannot locate.
        var day = await Resolver(null).LocateAsync(null, [new AgentLocateStop([2], "abcde xyz")], state, Provinces, default);
        var trip = await Resolver(null).LocateAsync(new AgentLocateStop(null, "abcde xyz"), [], state, Provinces, default);

        // STEP-03: Assert day 2 lost its place and the trip lost the named area, but not the GPS point.
        day.MissedDays.Should().Equal((short)2);
        AgentPlaceResolver.Apply(state, day).DayAreas.Should().BeNull();
        var moved = AgentPlaceResolver.Apply(state, trip);
        trip.TripAreaMissed.Should().BeTrue();
        moved.OriginMode.Should().Be(originKept ? "gps" : "none");
        AgentScopedPlanning.Area(moved, 1).Should().Match<object?>(area => (area != null) == originKept);
    }

    // TEST-29: A landmark the map cannot confirm is placed by the ward or district the model said it is in.
    /// <summary>Without parts the landmark stays unresolved; with them it takes the first part that is found, keeps its own label and is reported.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocateAsync_LandmarkWithParts_IsPlacedByItsArea(bool withParts)
    {
        // STEP-01: Locate day 1 at the museum with no map service, with or without the parts the model gave.
        string[]? parts = withParts ? ["Không Có Phường", "Hoàn Kiếm"] : null;
        var trip = await Resolver(null).LocateAsync(null, [new AgentLocateStop([1], "Bảo tàng Lịch sử Quốc gia", "landmark", parts)], new AgentState { Province = "Hà Nội" }, Provinces, default);

        // STEP-02: Assert the day sits in Hoan Kiem under the museum's name only when parts were given.
        if (!withParts)
        {
            trip.DayAreas.Should().BeEmpty();
            trip.Unresolved.Should().Equal("Bảo tàng Lịch sử Quốc gia");
            trip.ViaParts.Should().BeNull();
            return;
        }
        trip.DayAreas.Single().Label.Should().Be("Bảo Tàng Lịch Sử Quốc Gia");
        trip.DayAreas.Single().Latitude.Should().BeApproximately(21.03m, 0.01m);
        trip.Unresolved.Should().BeEmpty();
        trip.ViaParts.Should().Equal("Bảo tàng Lịch sử Quốc gia → Hoàn Kiếm");
    }

    // TEST-30: A town the model labelled a province but also read as the ward it is now ("thị xã Sơn Tây" → "Phường Sơn Tây").
    /// <summary>The name alone is never searched as a province; the ward in parts places the day, under the user's own name.</summary>
    [Fact]
    public async Task LocateAsync_TownReadAsProvinceWithWardParts_IsPlacedByTheWard()
    {
        // STEP-01: Locate day 1 at "Son Tay town" read as a province, with the ward the model gave and no map service.
        var trip = await Resolver(null).LocateAsync(null, [new AgentLocateStop([1], "Thị xã Sơn Tây", "province", ["Phường Hoàn Kiếm"])],
            new AgentState { Province = "Hà Nội" }, Provinces, default);

        // STEP-02: Assert the day sits at the ward in parts and keeps the name the user wrote.
        trip.DayAreas.Single().Label.Should().Be("Thị Xã Sơn Tây");
        trip.DayAreas.Single().Latitude.Should().BeApproximately(21.03m, 0.01m);
        trip.Unresolved.Should().BeEmpty();
        trip.ViaParts.Should().Equal("Thị xã Sơn Tây → Phường Hoàn Kiếm");
    }

    /// <summary>Locates day 1 at a place read with the given kind.</summary>
    private static Task<AgentTripPlaces> Locate(AgentPlaceResolver resolver, string? province, string? kind, string place) =>
        resolver.LocateAsync(null, [new AgentLocateStop([1], place, kind)], new AgentState { Province = province }, Provinces, default);

    /// <summary>Builds a catalog of dense Hoàn Kiếm, Ba Đình and Cầu Giấy areas and a thin Hoàng Mai, with addresses in the real format.</summary>
    private static AgentPlaceResolver Resolver(IPlaceSearchService? search)
    {
        var places = Enumerable.Range(0, 25).Select(_ => new AgentCatalogPlace("Hà Nội", "12 Phố Hàng Bạc, P. Hàng Đào, Hoàn Kiếm, Hà Nội", 21.03m, 105.85m))
            .Concat(Enumerable.Range(0, 25).Select(_ => new AgentCatalogPlace("Hà Nội", "5 Đội Cấn, P. Cống Vị, Ba Đình, Hà Nội", 21.04m, 105.83m)))
            .Concat(Enumerable.Range(0, 25).Select(_ => new AgentCatalogPlace("Hà Nội", "9 Xuân Thủy, P. Dịch Vọng, Cầu Giấy, Hà Nội", 21.03m, 105.79m)))
            .Concat(Enumerable.Range(0, 5).Select(_ => new AgentCatalogPlace("Hà Nội", "7 Giải Phóng, P. Giáp Bát, Hoàng Mai, Hà Nội", 20.98m, 105.84m)))
            .Append(new AgentCatalogPlace("Hà Nội", "1 Phố Hai Bà Trưng, Hoàn Kiếm, Hà Nội", 21.025m, 105.85m)).ToArray();
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetPublicPlacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(places);
        return new(catalog.Object, search);
    }

    /// <summary>Locates the stops as the model passes them, one day each, for a trip with the given province.</summary>
    private static Task<AgentTripPlaces> Locate(AgentPlaceResolver resolver, string? province, params (short Day, string? Place)[] stops) =>
        resolver.LocateAsync(null, stops.Select(stop => new AgentLocateStop([stop.Day], stop.Place)).ToArray(), new AgentState { Province = province }, Provinces, default);

    // TEST-31: A new itinerary keeps other days, replaces restated days, clears days set to the whole province and grows the trip only when it must.
    /// <summary>Ensures later messages refine the itinerary rather than replacing all of it.</summary>
    [Fact]
    public void Apply_MergesDaysAndGrowsTripOnlyWhenNeeded()
    {
        // STEP-01: Create state as AgentState and get applied from AgentPlaceResolver.Apply.
        var state = new AgentState { Province = "Hà Nội", NumDays = 4, DayAreas = [Area(1, "A"), Area(2, "B"), Area(3, "C")] };

        var applied = AgentPlaceResolver.Apply(state, new("Hà Nội", [Area(2, "Mới")], null, [3], [], 3));

        // STEP-02: Assert applied.DayAreas.Select(filtered) equals ((short)1, "A"), applied.NumDays is 4 and AgentPlaceResolver.Apply() matches the condition.
        applied.DayAreas!.Select(area => (area.DayNumber, area.Label)).Should().Equal(((short)1, "A"), ((short)2, "Mới"));
        applied.NumDays.Should().Be(4);
        AgentPlaceResolver.Apply(new AgentState(), new("Hà Nội", [Area(3, "X")], null, [], [], 3)).Should().Match<AgentState>(x => x.NumDays == 3 && x.Province == "Hà Nội");
    }

    // TEST-32: Moving a day drops the wider radius found for its old place, other days keep theirs, and a new whole-trip area drops them all.
    /// <summary>Ensures a radius widened for one place never carries over to the next.</summary>
    [Fact]
    public void Apply_MovedDay_DropsItsWidenedMeals()
    {
        // STEP-01: Create state as AgentState.
        var state = new AgentState { Province = "Hà Nội", NumDays = 2, WidenedMeals = [new(1, "lunch", 8m), new(2, "lunch", 8m)] };

        // STEP-02: Assert AgentPlaceResolver.Apply().WidenedMeals equals a new AgentWidenedMeal and AgentPlaceResolver.Apply().WidenedMeals is null.
        AgentPlaceResolver.Apply(state, new("Hà Nội", [Area(1, "Mới")], null, [], [], 0)).WidenedMeals.Should().Equal(new AgentWidenedMeal(2, "lunch", 8m));
        AgentPlaceResolver.Apply(state, new("Hà Nội", [], new("Hà Nội", "Cầu Giấy", 21.03m, 105.79m, 3m), [], [], 0)).WidenedMeals.Should().BeNull();
    }

    // TEST-33: One area for the trip becomes a pinned origin with its radius, the same fields a roadmap keeps.
    /// <summary>Ensures a whole-trip area reuses the existing origin and radius path, including commit.</summary>
    [Fact]
    public void Apply_TripArea_BecomesPinnedOrigin()
    {
        // STEP-01: Get applied from AgentPlaceResolver.Apply.
        var applied = AgentPlaceResolver.Apply(new AgentState(), new("Hà Nội", [], new("Hà Nội", "Cầu Giấy", 21.03m, 105.79m, 3m), [], [], 0));

        // STEP-02: Assert applied matches the condition.
        applied.Should().Match<AgentState>(x => x.OriginMode == "pinned" && x.OriginLabel == "Cầu Giấy" && x.OriginLatitude == 21.03m && x.RadiusKm == 3m && x.Province == "Hà Nội" && x.NamedAreaLabel == "Cầu Giấy");
    }

    // TEST-34: A known place is recognized without case or accents, from a day or the trip origin; other names are not.
    /// <summary>Ensures the catalog search guard only stops names the itinerary already holds.</summary>
    [Theory]
    [InlineData("hoàn kiếm", true)][InlineData("HOAN KIEM", true)][InlineData("Cầu Giấy", true)][InlineData("Phở Thìn", false)]
    public void IsKnownPlace_MatchesDayAndOriginLabels(string name, bool expected)
    {
        // STEP-01: Create state as AgentState.
        var state = new AgentState { DayAreas = [Area(1, "Hoàn Kiếm")], OriginLabel = "Cầu Giấy" };

        // STEP-02: Assert AgentPlaceResolver.IsKnownPlace() is expected.
        AgentPlaceResolver.IsKnownPlace(state, name).Should().Be(expected);
    }

    // TEST-35: A district is shown beside the place's name when known.
    /// <summary>Ensures a wrongly located place is visible in the first reply.</summary>
    [Fact]
    public void Describe_District_IsShown() =>
        // STEP-01: Assert AgentPlaceResolver.Describe() is the expected text.
        AgentPlaceResolver.Describe(Area(1, "Lăng Bác") with { District = "Ba Đình" }).Should().Be("ngày 1 quanh Lăng Bác (khu Ba Đình)");

    /// <summary>Builds a day area at a fixed Hà Nội point.</summary>
    private static AgentDayArea Area(short day, string label) => new(day, label, 21.03m, 105.85m, 3m);

    // TEST-36: A ward name is bounded by that ward: the day keeps the ward, its radius reaches only the ward's farthest restaurant, and a restaurant of
    // the ward next door inside that circle is not part of the day's area.
    /// <summary>"Hoàn Kiếm" holds Phường Hoàn Kiếm only, not Phường Cửa Nam beside it.</summary>
    [Fact]
    public async Task LocateAsync_WardName_IsBoundedByTheWard()
    {
        // STEP-01: Build four restaurants in Phường Hoàn Kiếm, about 1.1 km apart at most, and twenty in Phường Cửa Nam inside that circle.
        AgentCatalogPlace[] places =
        [
            new("Thành phố Hà Nội", "Phố Hàng Khay", 21.0260m, 105.8530m, "Phường Hoàn Kiếm"),
            new("Thành phố Hà Nội", "Phố Lý Quốc Sư", 21.0310m, 105.8480m, "Phường Hoàn Kiếm"),
            new("Thành phố Hà Nội", "Phố Hàng Hòm", 21.0330m, 105.8490m, "Phường Hoàn Kiếm"),
            new("Thành phố Hà Nội", "Phố Hàng Cá", 21.0360m, 105.8500m, "Phường Hoàn Kiếm"),
            .. Enumerable.Range(0, 20).Select(_ => new AgentCatalogPlace("Thành phố Hà Nội", "Phố Hàm Long", 21.0280m, 105.8500m, "Phường Cửa Nam"))
        ];
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetPublicPlacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(places);
        var resolver = new AgentPlaceResolver(catalog.Object, new Mock<IPlaceSearchService>(MockBehavior.Strict).Object);

        // STEP-02: Locate day 1 at Hoan Kiem and build the day's area.
        var trip = await resolver.LocateAsync(null, [new AgentLocateStop([1], "Hoàn Kiếm")], new AgentState { Province = "Thành phố Hà Nội" }, ["Thành phố Hà Nội"], default);
        var day = trip.DayAreas.Single();
        var area = AgentScopedPlanning.Area(new AgentState { NumDays = 1, DayAreas = [day] }, 1)!;

        // STEP-03: Assert the ward, a radius just past the farthest of its restaurants, and that only its own restaurants are inside.
        day.Wards.Should().Equal("Phường Hoàn Kiếm");
        day.RadiusKm.Should().Be(1m);
        places.Take(4).Should().OnlyContain(place => area.Contains(place.Latitude, place.Longitude, place.Ward));
        area.Contains(21.0280m, 105.8500m, "Phường Cửa Nam").Should().BeFalse();
        AgentPlaceResolver.Describe(day).Should().Be("ngày 1 ở Hoàn Kiếm (chỉ quán thuộc Phường Hoàn Kiếm)");
    }

}
