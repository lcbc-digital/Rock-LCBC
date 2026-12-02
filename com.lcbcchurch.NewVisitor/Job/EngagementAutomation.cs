using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using com.lcbcchurch.NewVisitor.Settings;
using com.lcbcchurch.NewVisitor.SystemKey;
using Newtonsoft.Json;
using Quartz;
using Rock;
using Rock.Attribute;
using Rock.Data;
using Rock.Jobs;
using Rock.Model;
using Rock.Reporting;
using Rock.Web.Cache;

namespace com.lcbcchurch.NewVisitor.Job
{
    /// <summary>
    /// Job to update engagement scoring based on the Engagement Automation settings.
    /// Engagement Automation tasks are tasks that update the engagement related attribute of person.
    /// </summary>

    #region Attributes

    [InteractionChannelField(
        "Interaction Channel",
        Description = "The Interaction channel to use.",
        IsRequired = true,
        Order = 0,
        Key = AttributeKey.InteractionChannel )]
    [BooleanField(
        "Enable Updating Family Campus",
        Description = "When enabled, the family's campus will be updated if any adults in the family have attendance at the campus.",
        DefaultBooleanValue = true,
        Order = 1,
        Key = AttributeKey.EnableUpdatingFamilyCampus
        )]
    [IntegerField(
        "Command Timeout",
        Description = "Maximum amount of time (in seconds) to wait for each SQL query to complete. Leave blank or set to zero to use the default for this job (300).",
        IsRequired = false,
        DefaultIntegerValue = DEFAULT_COMMAND_TIMEOUT_SECONDS,
        Order = 2,
        Key = AttributeKey.CommandTimeout )]
    [DisallowConcurrentExecution]

    #endregion Attributes
    public class EngagementAutomation : RockJob
    {
        private const string USER_PREFERENCE_KEY_ENGAGEMENT_SCORE = "lcbc_EngagementScoreResults";
        private const string SOURCE_OF_CHANGE = "Engagement Automation";
        private const int DEFAULT_COMMAND_TIMEOUT_SECONDS = 300;
        private HttpContext _httpContext = null;

        #region Attribute Keys

        private static class AttributeKey
        {
            public const string InteractionChannel = "InteractionChannel";
            public const string EnableUpdatingFamilyCampus = "EnableUpdatingFamilyCampus";
            public const string CommandTimeout = "CommandTimeout";
        }

        #endregion Attribute Keys

        #region Constructor

        /// <summary> 
        /// Empty constructor for job initialization
        /// <para>
        /// Jobs require a public empty constructor so that the
        /// scheduler can instantiate the class whenever it needs.
        /// </para>
        /// </summary>
        public EngagementAutomation()
        {
        }

        #endregion Constructor

        /// <summary>
        /// Updates engagement scores and, when enabled, family campuses.
        /// </summary>
        /// <exception cref="Exception">One or both steps failed, so the job is marked as an exception.</exception>
        public override void Execute()
        {
            var message = new StringBuilder();
            var exceptions = new List<Exception>();

            // The campus update runs even when scoring fails, since the two steps are independent.
            try
            {
                message.AppendLine( $@"Engagement Scoring: {CalculateEngagementScore()}" );
            }
            catch ( Exception ex )
            {
                message.AppendLine( ex.Message );
                exceptions.Add( ex );
            }

            if ( GetAttributeValue( AttributeKey.EnableUpdatingFamilyCampus ).AsBoolean() )
            {
                try
                {
                    message.AppendLine( $@"Update Family Campus: {UpdateFamilyCampus()}" );
                }
                catch ( Exception ex )
                {
                    message.AppendLine( ex.Message );
                    exceptions.Add( ex );
                }
            }

            var statusMessage = message.ToString();
            UpdateLastStatusMessage( statusMessage );

            // RockJobListener replaces the status message with the exception's message and unwraps a single-item AggregateException,
            // so the outer exception carries every step's result to keep a successful step's counts visible.
            if ( exceptions.Any() )
            {
                throw new Exception( statusMessage, new AggregateException( exceptions ) );
            }
        }

        #region Helper Methods

        /// <summary>
        /// Gets the number of seconds each of the job's SQL queries may run.
        /// </summary>
        /// <returns>The Command Timeout setting, or the job's default when the setting is blank or not positive.</returns>
        private int GetCommandTimeout()
        {
            var commandTimeout = GetAttributeValue( AttributeKey.CommandTimeout ).AsIntegerOrNull();
            if ( !commandTimeout.HasValue || commandTimeout.Value < 1 )
            {
                return DEFAULT_COMMAND_TIMEOUT_SECONDS;
            }

            return commandTimeout.Value;
        }

        /// <summary>
        /// Updates the family campus.
        /// </summary>
        /// <returns></returns>
        /// <exception cref="Exception">Could not determine the 'Family' group type.</exception>
        private string UpdateFamilyCampus()
        {
            try
            {
                UpdateLastStatusMessage( $"Processing campus updates." );

                var setting = Rock.Web.SystemSettings.GetValue( SystemSetting.LCBC_ENGAGEMENTSCORING_CONFIGURATION ).FromJsonOrNull<EngagementAutomationSetting>();

                var isValid = setting.BeginDateAttributeGuid.HasValue && setting.ScoreAttributeGuid.HasValue && setting.ScoringItems.Any();
                if ( !isValid )
                {
                    throw new Exception( "Engagement Scoring Settings are not correctly configured." );
                }

                var rockContext = new RockContext();
                rockContext.Database.CommandTimeout = GetCommandTimeout();

                var periodInDays = setting.WeeksInEngagementWindow * 7;
                var eligiblePersonIdQry = GetEligiblePeople( setting.BeginDateAttributeGuid.Value, periodInDays, rockContext );

                if ( !eligiblePersonIdQry.Any() )
                {
                    return $"No person found eligible for engagement scoring;";
                }

                // Campus follows the same attendance the job scores, so a family isn't moved by a one-off visit elsewhere.
                var attendanceGroupTypeIds = setting.ScoringItems
                    .Where( a => a.Type == ScoringItemType.AttendanceInGroupOfType || a.Type == ScoringItemType.AttendanceInGroupOfTypeCumulative )
                    .Select( a => GroupTypeCache.Get( a.EntityItemsGuid.FirstOrDefault() )?.Id )
                    .Where( a => a.HasValue )
                    .Select( a => a.Value )
                    .Distinct()
                    .ToList();

                if ( !attendanceGroupTypeIds.Any() )
                {
                    return "No attendance scoring items are configured, so no campuses were checked.";
                }

                var groupTypeFamily = GroupTypeCache.Get( Rock.SystemGuid.GroupType.GROUPTYPE_FAMILY );
                var adultRoleId = groupTypeFamily.Roles.First( a => a.Guid == Rock.SystemGuid.GroupRole.GROUPROLE_FAMILY_MEMBER_ADULT.AsGuid() ).Id;

                var currentDate = RockDateTime.Now.Date;
                var tomorrowDate = currentDate.AddDays( 1 );
                var startDate = currentDate.AddDays( -periodInDays );

                var familyQry = new PersonService( rockContext )
                    .Queryable().AsNoTracking()
                    .Where( p => eligiblePersonIdQry.Contains( p.Id ) && p.PrimaryFamilyId.HasValue )
                    .Select( p => p.PrimaryFamily );

                var familyCampusIds = familyQry
                    .Select( f => new { f.Id, f.CampusId } )
                    .Distinct()
                    .ToDictionary( a => a.Id, a => a.CampusId );

                var attendanceQry = new AttendanceService( rockContext )
                    .Queryable().AsNoTracking()
                    .Where( a =>
                        a.DidAttend == true &&
                        a.CampusId.HasValue &&
                        a.Occurrence.OccurrenceDate >= startDate &&
                        a.Occurrence.OccurrenceDate < tomorrowDate &&
                        a.Occurrence.GroupId.HasValue &&
                        attendanceGroupTypeIds.Contains( a.Occurrence.Group.GroupTypeId ) );

                var latestCampusIdByFamilyId = new GroupMemberService( rockContext )
                    .Queryable().AsNoTracking()
                    .Where( m => m.GroupRoleId == adultRoleId && familyQry.Any( f => f.Id == m.GroupId ) )
                    .Join( attendanceQry, m => m.PersonId, a => a.PersonAlias.PersonId, ( m, a ) => new { FamilyId = m.GroupId, a.CampusId, a.StartDateTime } )
                    .ToList()
                    .GroupBy( a => a.FamilyId )
                    .ToDictionary( a => a.Key, b => b.OrderByDescending( a => a.StartDateTime ).First().CampusId.Value );

                var changeFamilyCampusList = latestCampusIdByFamilyId
                    .Where( a => familyCampusIds[a.Key] != a.Value )
                    .ToDictionary( a => a.Key, a => a.Value );

                // Counters for displaying results
                int recordsProcessed = 0;
                int recordsUpdated = 0;
                int totalRecords = changeFamilyCampusList.Count();

                // Loop through each family
                foreach ( var familyId in changeFamilyCampusList.Keys )
                {
                    try
                    {
                        // Update the status on every 100th record
                        if ( recordsProcessed % 100 == 0 )
                        {
                            UpdateLastStatusMessage( $"Processing campus updates: {recordsProcessed:N0} of {totalRecords:N0} families processed; campus has been updated for {recordsUpdated:N0} of them." );
                        }

                        recordsProcessed++;

                        // Using a new rockcontext for each one (to improve performance)
                        var updateRockContext = new RockContext();
                        updateRockContext.SourceOfChange = SOURCE_OF_CHANGE;

                        // Get the family
                        var groupService = new GroupService( updateRockContext );
                        var family = groupService.Get( familyId );
                        // Update the campus
                        family.CampusId = changeFamilyCampusList[familyId];
                        updateRockContext.SaveChanges();

                        // Since we just successfully saved the change, increment the update counter
                        recordsUpdated++;
                    }
                    catch ( Exception ex )
                    {
                        // Log exception and keep on trucking.
                        ExceptionLogService.LogException( new Exception( $"Exception occurred trying to update campus for GroupId:{familyId}.", ex ), _httpContext );
                    }
                }

                // Format the result message
                return $"{recordsProcessed:N0} families were processed; campus was updated for {recordsUpdated:N0} of them.";
            }
            catch ( Exception ex )
            {
                throw new Exception( $"Update Family Campus failed: {ex.Message}", ex );
            }
        }

        /// <summary>
        /// calculate the engagement score.
        /// </summary>
        /// <returns></returns>
        private string CalculateEngagementScore()
        {
            try
            {
                UpdateLastStatusMessage( $"Processing engagement scoring." );

                var setting = Rock.Web.SystemSettings.GetValue( SystemSetting.LCBC_ENGAGEMENTSCORING_CONFIGURATION ).FromJsonOrNull<EngagementAutomationSetting>();

                var isValid = setting.BeginDateAttributeGuid.HasValue && setting.ScoreAttributeGuid.HasValue && setting.ScoringItems.Any();
                if ( !isValid )
                {
                    throw new Exception( "Engagement Scoring Settings are not correctly configured." );
                }

                var rockContext = new RockContext();
                rockContext.Database.CommandTimeout = GetCommandTimeout();

                var periodInDays = setting.WeeksInEngagementWindow * 7;
                var eligiblePersonIdQry = GetEligiblePeople( setting.BeginDateAttributeGuid.Value, periodInDays, rockContext );

                if ( !eligiblePersonIdQry.Any() )
                {
                    return $"No person found eligible for engagement scoring;";
                }

                Guid interactionChannelGuid = GetAttributeValue( "InteractionChannel" ).AsGuid();
                var interactionChannel = InteractionChannelCache.Get( interactionChannelGuid );
                var scoringItemDetails = new List<ScoringItemDetail>();
                foreach ( var item in setting.ScoringItems )
                {
                    var interactionComponent = GetComponent( interactionChannel, item );
                    List<int> entityIds = new List<int>();
                    int entityTypeId = default( int );

                    switch ( item.Type )
                    {
                        case ScoringItemType.GivenToAnAccount:
                            {
                                entityTypeId = EntityTypeCache.Get<FinancialAccount>().Id;
                                entityIds = new FinancialAccountService( rockContext ).GetListByGuids( item.EntityItemsGuid ).Select( a => a.Id ).ToList();
                            }
                            break;
                        case ScoringItemType.AttendanceInGroupOfType:
                        case ScoringItemType.AttendanceInGroupOfTypeCumulative:
                        case ScoringItemType.MemberOfGroupType:
                            {
                                entityTypeId = EntityTypeCache.Get<GroupType>().Id;
                                entityIds = new List<int>() { GroupTypeCache.Get( item.EntityItemsGuid.FirstOrDefault() ).Id };
                            }
                            break;
                        case ScoringItemType.InDataView:
                            {
                                entityTypeId = EntityTypeCache.Get<DataView>().Id;
                                entityIds = new DataViewService( rockContext ).GetListByGuids( item.EntityItemsGuid ).Select( a => a.Id ).ToList();
                            }
                            break;
                        case ScoringItemType.PersonAttribute:
                        case ScoringItemType.MemberOfGroupWithGroupTypeHavingAnAttribute:
                        default:
                            {
                                entityTypeId = EntityTypeCache.Get<Rock.Model.Attribute>().Id;
                                entityIds = new List<int>() { AttributeCache.Get( item.EntityItemsGuid.FirstOrDefault() ).Id };
                            }
                            break;
                    }
                    var scoringItem = new ScoringItemDetail()
                    {
                        ComponentId = interactionComponent.Id,
                        Guid = item.Guid,
                        EntityTypeId = entityTypeId,
                        EntityIds = entityIds,
                        Name = item.Name
                    };
                    scoringItemDetails.Add( scoringItem );
                }

                var scoringGuids = scoringItemDetails.Select( a => a.Guid ).ToList();
                var persons = new PersonService( rockContext ).Queryable().Where( p => eligiblePersonIdQry.Contains( p.Id ) ).ToList();

                var attributeCache = AttributeCache.Get( setting.ScoreAttributeGuid.Value );
                var preferenceKey = PersonPreferenceService.GetGlobalPreferencePrefix() + USER_PREFERENCE_KEY_ENGAGEMENT_SCORE;
                var storedPreferenceQry = new PersonPreferenceService( rockContext )
                    .Queryable()
                    .Where( a => a.Key == preferenceKey && !a.EntityTypeId.HasValue && eligiblePersonIdQry.Contains( a.PersonAlias.PersonId ) );

                var storedPreferenceByPersonId = storedPreferenceQry
                    .AsNoTracking()
                    .Select( a => new { a.PersonAlias.PersonId, a.Value, a.LastAccessedDateTime } )
                    .ToList()
                    .GroupBy( a => a.PersonId )
                    .ToDictionary( a => a.Key, b => b.OrderByDescending( a => a.LastAccessedDateTime ).First().Value );

                var storedScoreByPersonId = new AttributeValueService( rockContext )
                    .Queryable().AsNoTracking()
                    .Where( a => a.AttributeId == attributeCache.Id && a.EntityId.HasValue && eligiblePersonIdQry.Contains( a.EntityId.Value ) )
                    .Select( a => new { PersonId = a.EntityId.Value, a.Value } )
                    .ToList()
                    .GroupBy( a => a.PersonId )
                    .ToDictionary( a => a.Key, b => b.First().Value );

                /*
                    11/13/26 - JMH

                    Stored preferences are read in one query instead of through each person's
                    preference collection, and people whose results have not changed are skipped
                    when saving. Reading through the collection is what refreshed a preference's
                    last accessed date, and RockCleanup deletes a preference that has not been
                    accessed for two months, which is shorter than the engagement window.
                    The date is refreshed here in bulk so a skipped person is not scored again
                    from scratch after their preference is cleaned up.

                    Reason: Keep stored results alive for people the save loop skips.
                */
                var today = RockDateTime.Today;
                var now = RockDateTime.Now;
                rockContext.BulkUpdate(
                    storedPreferenceQry.Where( a => a.LastAccessedDateTime < today ),
                    a => new PersonPreference { LastAccessedDateTime = now } );

                List<EngagementScoreResult> engagementScoreResults = new List<EngagementScoreResult>();
                foreach ( var person in persons )
                {
                    var engagementScoreResult = new EngagementScoreResult()
                    {
                        PersonId = person.Id
                    };
                    storedPreferenceByPersonId.TryGetValue( person.Id, out var userPreference );
                    if ( string.IsNullOrWhiteSpace( userPreference ) )
                    {
                        engagementScoreResult.ItemScores = new List<ItemScore>();
                    }
                    else
                    {
                        engagementScoreResult.ItemScores = JsonConvert.DeserializeObject<List<ItemScore>>( userPreference )
                                                         .Where( a => scoringGuids.Contains( a.ScoringItemId ) )
                                                         .ToList();
                    }
                    engagementScoreResults.Add( engagementScoreResult );
                }

                var personIds = engagementScoreResults.Select( a => a.PersonId ).ToList();
                GetScoreBasedonType( setting, rockContext, eligiblePersonIdQry, personIds, engagementScoreResults );

                // Counter for displaying results
                int recordsProcessed = 0;
                int recordsUpdated = 0;

                foreach ( var person in persons )
                {
                    recordsProcessed++;
                    try
                    {
                        var engagementScoreResult = engagementScoreResults.LastOrDefault( a => a.PersonId == person.Id );
                        if ( engagementScoreResult == null )
                        {
                            continue;
                        }

                        var itemScoresJson = engagementScoreResult.ItemScores.ToJson();
                        var totalScore = engagementScoreResult.ItemScores.Select( a => a.Score ).DefaultIfEmpty( 0 ).Sum();
                        var changedItemScores = engagementScoreResult.ItemScores.Where( a => a.Score > 0 && a.IsChanged ).ToList();

                        var isPreferenceCurrent = storedPreferenceByPersonId.TryGetValue( person.Id, out var storedPreference ) && storedPreference == itemScoresJson;
                        var isScoreCurrent = storedScoreByPersonId.TryGetValue( person.Id, out var storedScore ) && storedScore == totalScore.ToString();
                        if ( isPreferenceCurrent && isScoreCurrent && !changedItemScores.Any() )
                        {
                            continue;
                        }

                        var updateRockContext = new RockContext();
                        var interactionService = new InteractionService( updateRockContext );
                        updateRockContext.SourceOfChange = SOURCE_OF_CHANGE;

                        foreach ( var item in changedItemScores )
                        {
                            var scoringItemDetail = scoringItemDetails.First( a => a.Guid == item.ScoringItemId );
                            var interaction = interactionService
                                .AddInteraction( scoringItemDetail.ComponentId, null, "Scored", item.Score.ToString(), person.PrimaryAliasId, item.Date.Value, null, null, null, null, null, null );
                            interaction.InteractionSummary = scoringItemDetail.Name;
                            interaction.RelatedEntityId = scoringItemDetail.EntityIds.FirstOrDefault();
                            interaction.RelatedEntityTypeId = scoringItemDetail.EntityTypeId;
                        }

                        updateRockContext.SaveChanges();

                        Helper.SaveAttributeValue( person, attributeCache, totalScore.ToString(), updateRockContext );

                        // The stored preference is what the next run compares against to skip people who are
                        // already scored, so it is saved only after the interactions and score are saved.
                        var personPreferences = PersonPreferenceCache.GetPersonPreferenceCollection( person );
                        personPreferences.SetValue( USER_PREFERENCE_KEY_ENGAGEMENT_SCORE, itemScoresJson );
                        personPreferences.Save();

                        recordsUpdated++;
                        
                    }
                    catch ( Exception ex )
                    {
                        // Log exception and keep on trucking.
                        ExceptionLogService.LogException( new Exception( $"Exception occurred trying to update engagement score PersonId:{person.Id}.", ex ), _httpContext );
                    }
                }
                // Format the result message
                return $"{recordsProcessed:N0} people were processed; {recordsUpdated:N0} people were updated;";
            }
            catch ( Exception ex )
            {
                throw new Exception( $"Engagement Scoring failed: {ex.Message}", ex );
            }
        }

        /// <summary>
        /// Update the score for each scoring items
        /// </summary>
        /// <param name="setting">The engagement automation setting.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <param name="eligiblePersonIdQry">The unexecuted query of eligible person identifiers, used as a subquery in each scoring query.</param>
        /// <param name="targetPersonIds">The target person identifiers.</param>
        /// <param name="engagementScoreResults">The engagement score results.</param>
        /// <returns></returns>
        private void GetScoreBasedonType( EngagementAutomationSetting setting, RockContext rockContext, IQueryable<int> eligiblePersonIdQry, List<int> targetPersonIds, List<EngagementScoreResult> engagementScoreResults )
        {
            /*
                11/10/26 - JMH

                The scoring queries filter on the eligible-people subquery rather than on
                nonScorePersonIds, so SQL Server sees one small, cacheable statement instead of
                an IN list of thousands of literal IDs. They can return rows for people who
                already have the item's score; UpdatePersonsScore only reads the people it is
                given, so those extra rows are ignored.

                Reason: Keep the scoring queries from timing out on large IN lists.
            */
            var periodInDays = setting.WeeksInEngagementWindow * 7;

            // Scoring items often share a group type, so each group type's attendance is read once and reused.
            var attendanceDatesByGroupTypeId = new Dictionary<int, Dictionary<int, List<DateTime>>>();
            Dictionary<int, List<DateTime>> GetAttendanceDates( int groupTypeId )
            {
                if ( !attendanceDatesByGroupTypeId.TryGetValue( groupTypeId, out var attendanceDates ) )
                {
                    attendanceDates = GetPeopleTotalAttendanceForGroupType( groupTypeId, periodInDays, eligiblePersonIdQry, rockContext );
                    attendanceDatesByGroupTypeId.Add( groupTypeId, attendanceDates );
                }

                return attendanceDates;
            }

            foreach ( var scoringItem in setting.ScoringItems )
            {
                bool attendanceInGroupOfTypeCumulative = scoringItem.Type == ScoringItemType.AttendanceInGroupOfTypeCumulative;

                var nonScorePersonIds = engagementScoreResults
                                            .Where( a => attendanceInGroupOfTypeCumulative || !a.ItemScores.Any( b => b.ScoringItemId == scoringItem.Guid && b.Score == scoringItem.Score ) )
                                            .Select( a => a.PersonId )
                                            .ToList();

                switch ( scoringItem.Type )
                {
                    case ScoringItemType.AttendanceInGroupOfType:
                        {
                            var groupType = GroupTypeCache.Get( scoringItem.EntityItemsGuid.FirstOrDefault() );
                            var attendedPersonIds = GetAttendanceDates( groupType.Id ).ToDictionary( a => a.Key, a => a.Value.Min() );
                            UpdatePersonsScore( engagementScoreResults, scoringItem, nonScorePersonIds, attendedPersonIds );
                        }
                        break;
                    case ScoringItemType.AttendanceInGroupOfTypeCumulative:
                        {
                            var groupType = GroupTypeCache.Get( scoringItem.EntityItemsGuid.FirstOrDefault() );
                            var personIdsWithAttendance = GetAttendanceDates( groupType.Id );
                            foreach ( var personId in targetPersonIds )
                            {
                                var engagementScoreResult = engagementScoreResults.LastOrDefault( a => a.PersonId == personId );
                                if ( engagementScoreResult == null )
                                {
                                    continue;
                                }

                                var itemScore = engagementScoreResult.ItemScores.FirstOrDefault( a => a.ScoringItemId == scoringItem.Guid );
                                if ( itemScore == null )
                                {
                                    itemScore = new ItemScore()
                                    {
                                        ScoringItemId = scoringItem.Guid
                                    };
                                    engagementScoreResult.ItemScores.Add( itemScore );
                                }

                                var score = default( int );
                                if ( personIdsWithAttendance.ContainsKey( personId ) )
                                {
                                    score = scoringItem.Score * personIdsWithAttendance[personId].Count;
                                }
                                if ( personIdsWithAttendance.ContainsKey( personId ) && score != itemScore.Score )
                                {
                                    itemScore.Score = score;
                                    itemScore.Date = personIdsWithAttendance[personId].OrderBy( a => a ).FirstOrDefault();
                                    itemScore.IsChanged = true;
                                }
                            }
                        }
                        break;
                    case ScoringItemType.MemberOfGroupType:
                        {
                            var groupType = GroupTypeCache.Get( scoringItem.EntityItemsGuid.FirstOrDefault() );
                            var activePersonIds = GetPeopleWhoAreActiveMemberOfGroupType( groupType.Id, periodInDays, eligiblePersonIdQry, rockContext );
                            UpdatePersonsScore( engagementScoreResults, scoringItem, nonScorePersonIds, activePersonIds );
                        }
                        break;
                    case ScoringItemType.PersonAttribute:
                        {
                            var attribute = AttributeCache.Get( scoringItem.EntityItemsGuid.FirstOrDefault() );
                            var activePersonIds = GetPeopleWithNewPersonAttributeValue( attribute.Id, periodInDays, eligiblePersonIdQry, rockContext );
                            UpdatePersonsScore( engagementScoreResults, scoringItem, nonScorePersonIds, activePersonIds );
                        }
                        break;
                    case ScoringItemType.MemberOfGroupWithGroupTypeHavingAnAttribute:
                        {
                            var attribute = AttributeCache.Get( scoringItem.EntityItemsGuid.FirstOrDefault() );
                            var activePersonIds = GetPeopleWithGroupTypeAttributeValue( attribute, scoringItem.EntityItemQualifierValue, periodInDays, eligiblePersonIdQry, rockContext );
                            UpdatePersonsScore( engagementScoreResults, scoringItem, nonScorePersonIds, activePersonIds );
                        }
                        break;
                    case ScoringItemType.GivenToAnAccount:
                        {
                            var contributionPersonIds = GetPeopleWhoContributed( scoringItem.EntityItemsGuid, periodInDays, eligiblePersonIdQry, nonScorePersonIds, rockContext );
                            UpdatePersonsScore( engagementScoreResults, scoringItem, nonScorePersonIds, contributionPersonIds );
                        }
                        break;
                    case ScoringItemType.InDataView:
                        {
                            var inDataViewPersonIds = GetPeopleWhoAreInDataView( scoringItem.EntityItemsGuid.FirstOrDefault(), periodInDays, eligiblePersonIdQry, rockContext );
                            UpdatePersonsScore( engagementScoreResults, scoringItem, nonScorePersonIds, inDataViewPersonIds.ToDictionary( a => a, b => RockDateTime.Now ) );
                        }
                        break;
                    default:
                        break;
                }
            }
        }

        /// <summary>
        /// Update the persons score
        /// </summary>
        /// <param name="engagementScoreResults">The engagement scoring result.</param>
        /// <param name="scoringItem">The scoring item.</param>
        /// <param name="targetPersonIds">The target person identifiers.</param>
        /// <param name="achieverPersonIds">The achiever person identifiers.</param>
        /// <returns></returns>
        private static void UpdatePersonsScore( List<EngagementScoreResult> engagementScoreResults, ScoringItem scoringItem, List<int> targetPersonIds, Dictionary<int, DateTime> achieverPersonIds )
        {
            foreach ( var personId in targetPersonIds )
            {
                var engagementScoreResult = engagementScoreResults.LastOrDefault( a => a.PersonId == personId );
                var itemScore = engagementScoreResult.ItemScores.FirstOrDefault( a => a.ScoringItemId == scoringItem.Guid );
                if ( itemScore == null )
                {
                    itemScore = new ItemScore()
                    {
                        ScoringItemId = scoringItem.Guid
                    };
                    engagementScoreResult.ItemScores.Add( itemScore );
                }

                if ( achieverPersonIds.ContainsKey( personId ) )
                {
                    itemScore.Score = scoringItem.Score;
                    itemScore.Date = achieverPersonIds[personId];
                    itemScore.IsChanged = true;
                }
            }
        }

        /// <summary>
        /// Gets the people who are eligible for scoring.
        /// </summary>
        /// <param name="engagementBeginDateAttributeGuid">The engagement end attribute guid.</param>
        /// <param name="periodInDays">The period in days.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <returns>An unexecuted query of the distinct identifiers of people whose engagement began within the period.</returns>
        private IQueryable<int> GetEligiblePeople( Guid engagementBeginDateAttributeGuid, int periodInDays, RockContext rockContext )
        {
            var personEntityTypeId = EntityTypeCache.Get( typeof( Person ) ).Id;
            var currentDate = RockDateTime.Now.Date;
            var beginDate = currentDate.AddDays( -periodInDays );
            var tomorrow = currentDate.AddDays( 1 );
            var attribute = AttributeCache.Get( engagementBeginDateAttributeGuid );
            var qry = new AttributeValueService( rockContext )
                .Queryable().AsNoTracking()
                .Where( a =>
                    a.AttributeId == attribute.Id &&
                    a.ValueAsDateTime.HasValue &&
                    a.ValueAsDateTime.Value >= beginDate &&
                    a.ValueAsDateTime.Value < tomorrow &&
                    a.Attribute.EntityTypeId == personEntityTypeId &&
                    a.EntityId.HasValue );

            return qry
                .Select( a => a.EntityId.Value )
                .Distinct();
        }

        /// <summary>
        /// Gets the type of the people who are active member of group.
        /// </summary>
        /// <param name="groupTypeId">The group type id.</param>
        /// <param name="periodInDays">The period in days.</param>
        /// <param name="eligiblePersonIdQry">The unexecuted query of eligible person identifiers.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <returns></returns>
        private Dictionary<int, DateTime> GetPeopleWhoAreActiveMemberOfGroupType( int groupTypeId, int periodInDays, IQueryable<int> eligiblePersonIdQry, RockContext rockContext )
        {
            var currentDate = RockDateTime.Now.Date;
            var tomorrowDate = currentDate.AddDays( 1 );
            var startDate = currentDate.AddDays( -periodInDays );

            var qry = new GroupMemberService( rockContext )
                .Queryable().AsNoTracking()
                .Where( a =>
                    a.Group.GroupTypeId == groupTypeId &&
                    a.CreatedDateTime >= startDate &&
                    a.CreatedDateTime < tomorrowDate &&
                    a.GroupMemberStatus == GroupMemberStatus.Active &&
                    eligiblePersonIdQry.Contains( a.PersonId ) );

            return qry
                .Select( a => new { a.PersonId, a.CreatedDateTime.Value } )
                .ToList()
                .GroupBy( a => a.PersonId )
                .ToDictionary( a => a.Key, b => b.Select( a => a.Value ).OrderBy( a => a ).FirstOrDefault() );
        }

        /// <summary>
        /// Gets the people total attendance who attended group with grouptypeId.
        /// </summary>
        /// <param name="groupTypeId">The group type id.</param>
        /// <param name="periodInDays">The period in days.</param>
        /// <param name="eligiblePersonIdQry">The unexecuted query of eligible person identifiers.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <returns></returns>
        private Dictionary<int, List<DateTime>> GetPeopleTotalAttendanceForGroupType( int groupTypeId, int periodInDays, IQueryable<int> eligiblePersonIdQry, RockContext rockContext )
        {
            var currentDate = RockDateTime.Now.Date;
            var tomorrowDate = currentDate.AddDays( 1 );
            var startDate = currentDate.AddDays( -periodInDays );

            var qry = new AttendanceService( rockContext )
                .Queryable().AsNoTracking()
                .Where( a =>
                    a.Occurrence.Group != null &&
                    a.Occurrence.Group.GroupTypeId == groupTypeId &&
                    a.Occurrence.OccurrenceDate >= startDate &&
                    a.Occurrence.OccurrenceDate < tomorrowDate &&
                    a.DidAttend.HasValue &&
                    a.DidAttend.Value == true &&
                    a.PersonAlias != null &&
                    eligiblePersonIdQry.Contains( a.PersonAlias.PersonId ) );

            return qry
                .Select( a => new { a.PersonAlias.PersonId, a.StartDateTime } )
                .ToList()
                .GroupBy( a => a.PersonId )
                .ToDictionary( a => a.Key, b => b.Select( a => a.StartDateTime ).ToList() );
        }

        /// <summary>
        /// Gets the people with new person attribute value updates.
        /// </summary>
        /// <param name="attribute">The attribute id.</param>
        /// <param name="periodInDays">The period in days.</param>
        /// <param name="eligiblePersonIdQry">The unexecuted query of eligible person identifiers.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <returns></returns>
        private Dictionary<int, DateTime> GetPeopleWithGroupTypeAttributeValue( AttributeCache attribute, string entityQualifierValue, int periodInDays, IQueryable<int> eligiblePersonIdQry, RockContext rockContext )
        {
            var currentDate = RockDateTime.Now.Date;
            var tomorrowDate = currentDate.AddDays( 1 );
            var startDate = currentDate.AddDays( -periodInDays );

            var groupTypeEntityTypeId = EntityTypeCache.Get( typeof( GroupType ) ).Id;
            var groupTypeService = new GroupTypeService( rockContext );
            var qry = groupTypeService.Queryable().AsNoTracking();

            List<int> groupTypeIds = new List<int>();
            var entityField = EntityHelper.GetEntityFieldForAttribute( attribute, false );
            if ( entityField != null )
            {
                var values = JsonConvert.DeserializeObject<List<string>>( entityQualifierValue );
                var parameterExpression = groupTypeService.ParameterExpression;
                var attributeExpression = Rock.Utility.ExpressionHelper.GetAttributeExpression( groupTypeService, parameterExpression, entityField, values );
                qry = qry.Where( parameterExpression, attributeExpression );
                groupTypeIds = qry.Select( a => a.Id ).ToList();
            }

            var personQry = new GroupMemberService( rockContext )
               .Queryable().AsNoTracking()
               .Where( a =>
                   groupTypeIds.Contains( a.Group.GroupTypeId ) &&
                   a.CreatedDateTime >= startDate &&
                   a.CreatedDateTime < tomorrowDate &&
                   a.GroupMemberStatus == GroupMemberStatus.Active &&
                   eligiblePersonIdQry.Contains( a.PersonId ) );

            return personQry
                .Select( a => new { a.PersonId, a.CreatedDateTime.Value } )
                .ToList()
                .GroupBy( a => a.PersonId )
                .ToDictionary( a => a.Key, b => b.Select( a => a.Value ).OrderBy( a => a ).FirstOrDefault() );
        }


        /// <summary>
        /// Gets the people with new person attribute value updates.
        /// </summary>
        /// <param name="attributeId">The attribute id.</param>
        /// <param name="periodInDays">The period in days.</param>
        /// <param name="eligiblePersonIdQry">The unexecuted query of eligible person identifiers.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <returns></returns>
        private Dictionary<int, DateTime> GetPeopleWithNewPersonAttributeValue( int attributeId, int periodInDays, IQueryable<int> eligiblePersonIdQry, RockContext rockContext )
        {
            var currentDate = RockDateTime.Now.Date;
            var tomorrowDate = currentDate.AddDays( 1 );
            var startDate = currentDate.AddDays( -periodInDays );

            var personEntityTypeId = EntityTypeCache.Get( typeof( Person ) ).Id;

            var qry = new AttributeValueService( rockContext )
                .Queryable().AsNoTracking()
                .Where( a =>
                    a.CreatedDateTime.HasValue &&
                    a.CreatedDateTime.Value >= startDate &&
                    a.CreatedDateTime.Value < tomorrowDate &&
                    a.Value != null &&
                    a.Value != string.Empty &&
                    a.Attribute.EntityTypeId == personEntityTypeId &&
                    a.AttributeId == attributeId &&
                    a.EntityId.HasValue &&
                    eligiblePersonIdQry.Contains( a.EntityId.Value ) );

            return qry
                .Select( a => new { PersonId = a.EntityId.Value, CreatedDateTime = a.CreatedDateTime.Value } )
                .ToList()
                .GroupBy( a => a.PersonId )
                .ToDictionary( a => a.Key, b => b.Select( a => a.CreatedDateTime ).OrderBy( a => a ).FirstOrDefault() );
        }

        /// <summary>
        /// Gets the people who are in dataview.
        /// </summary>
        /// <param name="accountsGuid">The account guid.</param>
        /// <param name="periodInDays">The period in days.</param>
        /// <param name="eligiblePersonIdQry">The unexecuted query of eligible person identifiers.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <returns></returns>
        private List<int> GetPeopleWhoAreInDataView( Guid dataViewGuid, int periodInDays, IQueryable<int> eligiblePersonIdQry, RockContext rockContext )
        {
            var currentDate = RockDateTime.Now.Date;
            var tomorrowDate = currentDate.AddDays( 1 );
            var startDate = currentDate.AddDays( -periodInDays );

            var dataView = new DataViewService( rockContext ).Get( dataViewGuid );
            if ( dataView != null )
            {
                var errors = new List<string>();
                var dataViewGetQueryArgs = new DataViewGetQueryArgs
                {
                    // The data view query must share rockContext so EF can use the eligible-people subquery in it.
                    // GetQuery sets the timeout on that shared context, so it is given the job's timeout to keep it for later queries.
                    DbContext = rockContext,
                    DatabaseTimeoutSeconds = GetCommandTimeout()
                };

                return dataView.GetQuery( dataViewGetQueryArgs )
                    .Where( a => eligiblePersonIdQry.Contains( a.Id ) )
                    .Select( a => a.Id )
                    .ToList();
            }
            else
            {
                return new List<int>();
            }
        }

        /// <summary>
        /// Gets the people with who contributed.
        /// </summary>
        /// <param name="accountsGuid">The account guid.</param>
        /// <param name="periodInDays">The period in days.</param>
        /// <param name="eligiblePersonIdQry">The unexecuted query of eligible person identifiers.</param>
        /// <param name="targetPersonIds">The people who can be credited with a gift made through their giving group.</param>
        /// <param name="rockContext">The rock context.</param>
        /// <returns></returns>
        private Dictionary<int, DateTime> GetPeopleWhoContributed( List<Guid> accountsGuid, int periodInDays, IQueryable<int> eligiblePersonIdQry, List<int> targetPersonIds, RockContext rockContext )
        {
            var currentDate = RockDateTime.Now.Date;
            var tomorrowDate = currentDate.AddDays( 1 );
            var startDate = currentDate.AddDays( -periodInDays );

            var accounts = new FinancialAccountService( rockContext ).GetListByGuids( accountsGuid );
            List<int> accountIds = new List<int>();
            foreach ( var item in accounts )
            {
                accountIds.Add( item.Id );
                var childAccountIds = item.ChildAccounts.Select( a => a.Id ).ToList();
                if ( childAccountIds.Any() )
                {
                    accountIds.AddRange( childAccountIds );
                }
            }

            int transactionTypeContributionId = DefinedValueCache.Get( Rock.SystemGuid.DefinedValue.TRANSACTION_TYPE_CONTRIBUTION.AsGuid() ).Id;

            var eligiblePersonQry = new PersonService( rockContext ).Queryable()
                                 .Where( p => eligiblePersonIdQry.Contains( p.Id ) );

            var financialTransactionQry = new FinancialTransactionDetailService( rockContext ).Queryable()
                                    .Where( a => a.Transaction.TransactionTypeValueId == transactionTypeContributionId &&
                                    a.Transaction.AuthorizedPersonAliasId.HasValue &&
                                    a.Transaction.TransactionDateTime >= startDate &&
                                    a.Transaction.TransactionDateTime < tomorrowDate &&
                                    a.Amount > 0 &&
                                    accountIds.Contains( a.AccountId ) );

            // Projecting each gift to its giver before filtering keeps EF from re-joining every person inside the subqueries.
            var giftQry = financialTransactionQry
                                    .Select( a => new
                                    {
                                        a.Transaction.AuthorizedPersonAlias.PersonId,
                                        a.Transaction.AuthorizedPersonAlias.Person.GivingGroupId,
                                        TransactionDateTime = a.Transaction.TransactionDateTime.Value
                                    } );

            //non giving group persons
            var nonGivingPersonIdsWithDate = giftQry
                                    .Where( a => !a.GivingGroupId.HasValue && eligiblePersonIdQry.Contains( a.PersonId ) )
                                    .Select( a => new { a.PersonId, a.TransactionDateTime } )
                                    .ToList()
                                    .GroupBy( a => a.PersonId )
                                    .ToDictionary( a => a.Key, b => b.Select( a => a.TransactionDateTime ).OrderBy( a => a ).FirstOrDefault() );


            var givingGroupIdQry = eligiblePersonQry
                                    .Where( p => p.GivingGroupId.HasValue )
                                    .Select( p => p.GivingGroupId.Value );
            var nonGivingGroupIdsWithDate = giftQry
                                    .Where( a => a.GivingGroupId.HasValue && givingGroupIdQry.Contains( a.GivingGroupId.Value ) )
                                    .Select( a => new { GivingGroupId = a.GivingGroupId.Value, a.TransactionDateTime } )
                                    .ToList()
                                    .GroupBy( a => a.GivingGroupId )
                                    .ToDictionary( a => a.Key, b => b.Select( a => a.TransactionDateTime ).OrderBy( a => a ).FirstOrDefault() );

            // A gift made through a giving group credits one target person in that group.
            var targetPersonIdSet = new HashSet<int>( targetPersonIds );
            var targetPersonIdByGivingGroupId = eligiblePersonQry
                                    .Where( p => p.GivingGroupId.HasValue )
                                    .Select( p => new { p.Id, GivingGroupId = p.GivingGroupId.Value } )
                                    .ToList()
                                    .Where( a => targetPersonIdSet.Contains( a.Id ) )
                                    .GroupBy( a => a.GivingGroupId )
                                    .ToDictionary( a => a.Key, b => b.First().Id );

            foreach ( var key in nonGivingGroupIdsWithDate.Keys )
            {
                if ( targetPersonIdByGivingGroupId.TryGetValue( key, out var personId ) )
                {
                    nonGivingPersonIdsWithDate.AddOrReplace( personId, nonGivingGroupIdsWithDate[key] );
                }
            }

            return nonGivingPersonIdsWithDate;
        }

        /// <summary>
        /// Gets the component.
        /// </summary>
        /// <param name="channel">The channel.</param>
        /// <param name="scoringItem">The scoringItem.</param>
        /// <returns></returns>
        private InteractionComponentCache GetComponent( InteractionChannelCache channel, ScoringItem scoringItem )
        {
            var interactionComponentIds = new InteractionComponentService( new RockContext() )
                .GetByChannelId( channel.Id )
                .Select( v => v.Id )
                .ToList();

            var components = new List<InteractionComponentCache>();

            foreach ( var id in interactionComponentIds )
            {
                var componentCache = InteractionComponentCache.Get( id );
                if ( componentCache != null )
                {
                    components.Add( componentCache );
                }
            }

            // Find by Name
            var component = components.FirstOrDefault( c => c.Name.Equals( scoringItem.Name, StringComparison.OrdinalIgnoreCase ) );
            if ( component != null )
            {
                return component;
            }

            // If still no match, and we have a name, create a new channel
            using ( var newRockContext = new RockContext() )
            {
                var interactionComponent = new InteractionComponent();
                interactionComponent.Name = scoringItem.Name;
                interactionComponent.ComponentData = scoringItem.IconCssClass;
                interactionComponent.InteractionChannelId = channel.Id;
                new InteractionComponentService( newRockContext ).Add( interactionComponent );
                newRockContext.SaveChanges();

                return InteractionComponentCache.Get( interactionComponent.Id );
            }
        }
        #endregion Helper Methods

        #region Helper Classes

        /// <summary>
        /// Helper class for engagement scoring result
        /// </summary>
        public class EngagementScoreResult
        {
            /// <summary>
            /// Gets or sets the person identifier.
            /// </summary>
            /// <value>
            /// The person identifier.
            /// </value>
            public int PersonId { get; set; }

            /// <summary>
            /// Gets or sets the item scores.
            /// </summary>
            /// <value>
            /// The item scores.
            /// </value>
            public List<ItemScore> ItemScores { get; set; }
        }

        /// <summary>
        /// Item Score
        /// </summary>
        public class ItemScore
        {
            /// <summary>
            /// Gets or sets the scoring item identifier.
            /// </summary>
            /// <value>
            /// The scoring item identifier.
            /// </value>
            public Guid ScoringItemId { get; set; }

            /// <summary>
            /// Gets or sets the date.
            /// </summary>
            /// <value>
            /// The date.
            /// </value>
            public DateTime? Date { get; set; }

            /// <summary>
            /// Gets or sets the score.
            /// </summary>
            /// <value>
            /// The score.
            /// </value>
            public int Score { get; set; }

            /// <summary>
            /// Gets or sets the IsChanged.
            /// </summary>
            /// <value>
            /// The IsChanged.
            /// </value>
            [JsonIgnore]
            public bool IsChanged { get; set; }
        }

        /// <summary>
        /// Helper class to temporarily keep all the scoring item detail
        /// </summary>
        public class ScoringItemDetail
        {
            /// <summary>
            /// Gets or sets the identifier.
            /// </summary>
            /// <value>
            /// The identifier.
            /// </value>
            public Guid Guid { get; set; }

            /// <summary>
            /// Gets or sets the name.
            /// </summary>
            /// <value>
            /// The name.
            /// </value>
            public string Name { get; set; }

            /// <summary>
            /// Gets or sets the component identifier.
            /// </summary>
            /// <value>
            /// The component identifier.
            /// </value>
            public int ComponentId { get; set; }

            /// <summary>
            /// Gets or sets the entity type identifier.
            /// </summary>
            /// <value>
            /// The entity type identifier.
            /// </value>
            public int EntityTypeId { get; set; }

            /// <summary>
            /// Gets or sets the entity identifier.
            /// </summary>
            /// <value>
            /// The entity identifier.
            /// </value>
            public List<int> EntityIds { get; set; }
        }

        #endregion
    }
}