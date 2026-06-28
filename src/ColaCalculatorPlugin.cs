using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace DCFS.ColaCalculator
{
    /// <summary>
    /// DCFS COLA Calculator Plugin.
    /// <para>
    /// After a Case (incident) is created or updated, this plugin calculates a
    /// year-by-year Cost-of-Living Adjustment (COLA) projection for the associated
    /// child benefit, up to the point the child turns 18.  Each projection year is
    /// stored as a <c>dcfs_colaprojection</c> child record, and the total benefit
    /// is written back to the parent incident.
    /// </para>
    /// <remarks>
    /// Registration:
    ///   Entity:  incident
    ///   Messages: Create, Update
    ///   Stage:   Post-Operation (40)
    ///   Mode:    Synchronous (0)
    ///   Filtering Attributes: dcfs_childbirthdate, dcfs_benefittype
    ///   Post-Image Alias: PostImage (with dcfs_childbirthdate, dcfs_benefittype)
    /// </remarks>
    /// </summary>
    public class ColaCalculatorPlugin : IPlugin
    {
        // -----------------------------------------------------------------------
        //  Constants
        // -----------------------------------------------------------------------

        /// <summary>
        /// Compile-time constants for the COLA Calculator plugin.
        /// All monetary amounts are expressed in US Dollars (USD).
        /// COLA rate and base amounts reflect Illinois DCFS FY2024 figures.
        /// </summary>
        public static class ColaConstants
        {
            // ---- Entity / field names ----------------------------------------

            /// <summary>Incident (case) logical entity name.</summary>
            public const string IncidentEntity = "incident";

            /// <summary>Logical name of the COLA projection child entity.</summary>
            public const string ColaProjectionEntity = "dcfs_colaprojection";

            /// <summary>Child's date-of-birth field on the incident.</summary>
            public const string ChildBirthDateField = "dcfs_childbirthdate";

            /// <summary>Benefit type option-set field on the incident.</summary>
            public const string BenefitTypeField = "dcfs_benefittype";

            /// <summary>Stores the aggregate projected benefit on the incident.</summary>
            public const string TotalProjectedBenefitField = "dcfs_totalprojectedbenefit";

            /// <summary>Year-offset field on the projection record (1-based year number).</summary>
            public const string YearOffsetField = "dcfs_yearoffset";

            /// <summary>Calendar year of this projection row.</summary>
            public const string ProjectedYearField = "dcfs_projectedyear";

            /// <summary>Child's age in the projection year.</summary>
            public const string ChildAgeField = "dcfs_childage";

            /// <summary>Projected monthly benefit amount (Money).</summary>
            public const string MonthlyAmountField = "dcfs_monthlyamount";

            /// <summary>Projected annual benefit amount (Money) = monthly × 12.</summary>
            public const string AnnualAmountField = "dcfs_annualamount";

            /// <summary>Lookup to the parent incident on the projection record.</summary>
            public const string ParentIncidentIdField = "dcfs_parentincidentid";

            /// <summary>Post-image alias registered on the plugin step.</summary>
            public const string PostImageAlias = "PostImage";

            // ---- Option-set values -------------------------------------------

            /// <summary>BenefitType = Single person.</summary>
            public const int BenefitTypeSingle = 1;

            /// <summary>BenefitType = Couple.</summary>
            public const int BenefitTypeCouple = 2;

            // ---- Financial constants -----------------------------------------

            /// <summary>Illinois DCFS FY2024 base monthly benefit for a single person (USD).</summary>
            public const decimal SingleBaseMonthlyAmount = 967.00m;

            /// <summary>Illinois DCFS FY2024 base monthly benefit for a couple (USD).</summary>
            public const decimal CoupleBaseMonthlyAmount = 1_450.00m;

            /// <summary>Annual COLA rate (2.5 % per year).</summary>
            public const double ColaRate = 0.025;

            /// <summary>Age at which child benefit eligibility ends.</summary>
            public const int EligibilityEndAge = 18;
        }

        // -----------------------------------------------------------------------
        //  IPlugin.Execute entry point
        // -----------------------------------------------------------------------

        /// <summary>
        /// Entry point called by the Dataverse execution pipeline.
        /// </summary>
        /// <param name="serviceProvider">Service provider injected by the sandbox runtime.</param>
        /// <exception cref="InvalidPluginExecutionException">
        /// Thrown on unrecoverable errors during projection calculation or persistence.
        /// </exception>
        public void Execute(IServiceProvider serviceProvider)
        {
            // ------------------------------------------------------------------
            // 1. Resolve services
            // ------------------------------------------------------------------
            if (serviceProvider == null)
                throw new ArgumentNullException(nameof(serviceProvider));

            ITracingService tracingService =
                (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            IPluginExecutionContext context =
                (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));

            IOrganizationServiceFactory serviceFactory =
                (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));

            IOrganizationService orgService =
                serviceFactory.CreateOrganizationService(context.UserId);

            tracingService.Trace(
                "[ColaCalculator] Plugin triggered. Message={0}, Stage={1}, Entity={2}",
                context.MessageName, context.Stage, context.PrimaryEntityName);

            // ------------------------------------------------------------------
            // 2. Guard clauses
            // ------------------------------------------------------------------
            if (!context.InputParameters.Contains("Target") ||
                !(context.InputParameters["Target"] is Entity))
            {
                tracingService.Trace("[ColaCalculator] Target missing or not an Entity. Exiting.");
                return;
            }

            Entity target = (Entity)context.InputParameters["Target"];

            if (!string.Equals(target.LogicalName, ColaConstants.IncidentEntity, StringComparison.OrdinalIgnoreCase))
            {
                tracingService.Trace("[ColaCalculator] Wrong entity '{0}'. Exiting.", target.LogicalName);
                return;
            }

            // ------------------------------------------------------------------
            // 3. Read dcfs_childbirthdate (check Target then post-image)
            // ------------------------------------------------------------------
            DateTime? childBirthDate = ReadDateTimeField(
                ColaConstants.ChildBirthDateField, target, context, tracingService);

            if (childBirthDate == null)
            {
                tracingService.Trace(
                    "[ColaCalculator] dcfs_childbirthdate not set on this record. " +
                    "Cannot calculate projections. Exiting gracefully.");
                return;
            }

            // ------------------------------------------------------------------
            // 4. Read dcfs_benefittype (check Target then post-image)
            // ------------------------------------------------------------------
            OptionSetValue? benefitTypeValue = ReadOptionSetField(
                ColaConstants.BenefitTypeField, target, context, tracingService);

            if (benefitTypeValue == null)
            {
                tracingService.Trace(
                    "[ColaCalculator] dcfs_benefittype not set. Cannot calculate projections. Exiting gracefully.");
                return;
            }

            // ------------------------------------------------------------------
            // 5. Determine base amount
            // ------------------------------------------------------------------
            decimal baseMonthlyAmount = ResolveBaseAmount(benefitTypeValue.Value, tracingService);
            tracingService.Trace("[ColaCalculator] Base monthly amount: {0:C}", baseMonthlyAmount);

            // ------------------------------------------------------------------
            // 6. Calculate years remaining until child turns 18
            // ------------------------------------------------------------------
            DateTime today = DateTime.UtcNow.Date;
            int currentAge = CalculateAge(childBirthDate.Value, today);
            int currentYear = today.Year;
            int yearsRemaining = ColaConstants.EligibilityEndAge - currentAge;

            tracingService.Trace(
                "[ColaCalculator] Child DOB={0:d}, Current Age={1}, Years remaining until 18={2}",
                childBirthDate.Value, currentAge, yearsRemaining);

            if (yearsRemaining <= 0)
            {
                tracingService.Trace(
                    "[ColaCalculator] Child is already {0} years old (>= 18). " +
                    "Setting dcfs_totalprojectedbenefit to $0 and exiting.", currentAge);

                UpdateTotalProjectedBenefit(target.Id, 0m, orgService, tracingService);
                return;
            }

            // ------------------------------------------------------------------
            // 7. Delete existing projection records for this incident
            // ------------------------------------------------------------------
            DeleteExistingProjections(target.Id, orgService, tracingService);

            // ------------------------------------------------------------------
            // 8. Build and persist year-by-year projections
            // ------------------------------------------------------------------
            List<Entity> projections = BuildProjections(
                target.Id,
                baseMonthlyAmount,
                currentYear,
                currentAge,
                yearsRemaining,
                tracingService);

            decimal totalProjectedBenefit = 0m;

            foreach (Entity projection in projections)
            {
                orgService.Create(projection);
                totalProjectedBenefit += ((Money)projection[ColaConstants.AnnualAmountField]).Value;
            }

            tracingService.Trace(
                "[ColaCalculator] Created {0} projection record(s). Total projected benefit: {1:C}",
                projections.Count, totalProjectedBenefit);

            // ------------------------------------------------------------------
            // 9. Write total back to the incident
            // ------------------------------------------------------------------
            UpdateTotalProjectedBenefit(target.Id, totalProjectedBenefit, orgService, tracingService);

            tracingService.Trace("[ColaCalculator] Plugin completed successfully.");
        }

        // -----------------------------------------------------------------------
        //  Private helper methods
        // -----------------------------------------------------------------------

        /// <summary>
        /// Reads a <see cref="DateTime"/> field from the Target entity, falling back to
        /// the registered post-image if the field is absent from the Target.
        /// </summary>
        private static DateTime? ReadDateTimeField(
            string fieldName,
            Entity target,
            IPluginExecutionContext context,
            ITracingService tracingService)
        {
            if (target.Contains(fieldName))
            {
                DateTime? value = target.GetAttributeValue<DateTime?>(fieldName);
                tracingService.Trace("[ColaCalculator] Read '{0}' from Target: {1}", fieldName, value);
                return value == DateTime.MinValue ? null : value;
            }

            if (context.PostEntityImages.Contains(ColaConstants.PostImageAlias))
            {
                Entity postImage = context.PostEntityImages[ColaConstants.PostImageAlias];
                if (postImage.Contains(fieldName))
                {
                    DateTime? value = postImage.GetAttributeValue<DateTime?>(fieldName);
                    tracingService.Trace("[ColaCalculator] Read '{0}' from post-image: {1}", fieldName, value);
                    return value == DateTime.MinValue ? null : value;
                }
            }

            tracingService.Trace("[ColaCalculator] Field '{0}' not found on Target or post-image.", fieldName);
            return null;
        }

        /// <summary>
        /// Reads an <see cref="OptionSetValue"/> field from the Target entity,
        /// falling back to the post-image when absent.
        /// </summary>
        private static OptionSetValue? ReadOptionSetField(
            string fieldName,
            Entity target,
            IPluginExecutionContext context,
            ITracingService tracingService)
        {
            if (target.Contains(fieldName))
            {
                OptionSetValue? value = target.GetAttributeValue<OptionSetValue>(fieldName);
                tracingService.Trace("[ColaCalculator] Read '{0}' from Target: {1}", fieldName, value?.Value);
                return value;
            }

            if (context.PostEntityImages.Contains(ColaConstants.PostImageAlias))
            {
                Entity postImage = context.PostEntityImages[ColaConstants.PostImageAlias];
                if (postImage.Contains(fieldName))
                {
                    OptionSetValue? value = postImage.GetAttributeValue<OptionSetValue>(fieldName);
                    tracingService.Trace("[ColaCalculator] Read '{0}' from post-image: {1}", fieldName, value?.Value);
                    return value;
                }
            }

            tracingService.Trace("[ColaCalculator] Field '{0}' not found on Target or post-image.", fieldName);
            return null;
        }

        /// <summary>
        /// Returns the Illinois DCFS FY2024 base monthly benefit for the given benefit type.
        /// </summary>
        /// <param name="benefitTypeValue">Option-set integer for the benefit type.</param>
        /// <param name="tracingService">Tracing service.</param>
        /// <returns>Base monthly amount in USD.</returns>
        /// <exception cref="InvalidPluginExecutionException">
        /// Thrown if the benefit type value is not recognised.
        /// </exception>
        private static decimal ResolveBaseAmount(int benefitTypeValue, ITracingService tracingService)
        {
            tracingService.Trace("[ColaCalculator] Resolving base amount for BenefitType={0}", benefitTypeValue);

            switch (benefitTypeValue)
            {
                case ColaConstants.BenefitTypeSingle:
                    return ColaConstants.SingleBaseMonthlyAmount;

                case ColaConstants.BenefitTypeCouple:
                    return ColaConstants.CoupleBaseMonthlyAmount;

                default:
                    string msg = $"[ColaCalculator] Unrecognised dcfs_benefittype value: {benefitTypeValue}.";
                    tracingService.Trace(msg);
                    throw new InvalidPluginExecutionException(msg);
            }
        }

        /// <summary>
        /// Calculates a person's age on a given reference date.
        /// </summary>
        /// <param name="dateOfBirth">Date of birth (UTC).</param>
        /// <param name="referenceDate">The date to calculate age relative to (UTC).</param>
        /// <returns>Age in whole years.</returns>
        internal static int CalculateAge(DateTime dateOfBirth, DateTime referenceDate)
        {
            int age = referenceDate.Year - dateOfBirth.Year;

            // Subtract a year if the birthday hasn't occurred yet this calendar year.
            if (dateOfBirth.Date > referenceDate.AddYears(-age))
                age--;

            return age < 0 ? 0 : age;
        }

        /// <summary>
        /// Deletes all existing <c>dcfs_colaprojection</c> records linked to the
        /// specified incident.  This is performed before regenerating projections
        /// to ensure stale data is removed.
        /// </summary>
        /// <param name="incidentId">Primary key of the parent incident.</param>
        /// <param name="orgService">Authenticated organisation service.</param>
        /// <param name="tracingService">Tracing service.</param>
        private static void DeleteExistingProjections(
            Guid incidentId,
            IOrganizationService orgService,
            ITracingService tracingService)
        {
            tracingService.Trace(
                "[ColaCalculator] Querying existing projection records for incident {0}.", incidentId);

            QueryExpression query = new QueryExpression(ColaConstants.ColaProjectionEntity)
            {
                ColumnSet = new ColumnSet(false) // only need the IDs
            };
            query.Criteria.AddCondition(
                ColaConstants.ParentIncidentIdField,
                ConditionOperator.Equal,
                incidentId);

            EntityCollection existing = orgService.RetrieveMultiple(query);
            tracingService.Trace(
                "[ColaCalculator] Deleting {0} existing projection record(s).", existing.Entities.Count);

            foreach (Entity record in existing.Entities)
                orgService.Delete(ColaConstants.ColaProjectionEntity, record.Id);
        }

        /// <summary>
        /// Builds the list of <c>dcfs_colaprojection</c> <see cref="Entity"/> objects
        /// for each year from 1 to <paramref name="yearsRemaining"/>.
        /// </summary>
        /// <param name="incidentId">Parent incident GUID.</param>
        /// <param name="baseMonthlyAmount">FY2024 base monthly amount before COLA.</param>
        /// <param name="currentYear">The current calendar year.</param>
        /// <param name="currentAge">Child's current age in whole years.</param>
        /// <param name="yearsRemaining">Number of projection years (until the child turns 18).</param>
        /// <param name="tracingService">Tracing service.</param>
        /// <returns>A populated list of projection entities ready to be created in Dataverse.</returns>
        internal static List<Entity> BuildProjections(
            Guid incidentId,
            decimal baseMonthlyAmount,
            int currentYear,
            int currentAge,
            int yearsRemaining,
            ITracingService tracingService)
        {
            List<Entity> projections = new List<Entity>();

            for (int year = 1; year <= yearsRemaining; year++)
            {
                // projectedMonthly = base × (1 + COLA_RATE)^year
                double growthFactor = Math.Pow(1.0 + ColaConstants.ColaRate, year);
                decimal projectedMonthly = Math.Round((decimal)((double)baseMonthlyAmount * growthFactor), 2);
                decimal projectedAnnual  = Math.Round(projectedMonthly * 12, 2);

                tracingService.Trace(
                    "[ColaCalculator] Year {0}: growth={1:F6}, monthly={2:C}, annual={3:C}",
                    year, growthFactor, projectedMonthly, projectedAnnual);

                Entity projection = new Entity(ColaConstants.ColaProjectionEntity);
                projection[ColaConstants.YearOffsetField]       = year;
                projection[ColaConstants.ProjectedYearField]    = currentYear + year;
                projection[ColaConstants.ChildAgeField]         = currentAge + year;
                projection[ColaConstants.MonthlyAmountField]    = new Money(projectedMonthly);
                projection[ColaConstants.AnnualAmountField]     = new Money(projectedAnnual);
                projection[ColaConstants.ParentIncidentIdField] =
                    new EntityReference(ColaConstants.IncidentEntity, incidentId);

                projections.Add(projection);
            }

            return projections;
        }

        /// <summary>
        /// Updates the <c>dcfs_totalprojectedbenefit</c> Money field on the parent incident.
        /// Uses a targeted update to avoid touching any other fields on the record.
        /// </summary>
        /// <param name="incidentId">Primary key of the incident to update.</param>
        /// <param name="totalAmount">Total projected benefit (sum of all annual amounts).</param>
        /// <param name="orgService">Authenticated organisation service.</param>
        /// <param name="tracingService">Tracing service.</param>
        private static void UpdateTotalProjectedBenefit(
            Guid incidentId,
            decimal totalAmount,
            IOrganizationService orgService,
            ITracingService tracingService)
        {
            tracingService.Trace(
                "[ColaCalculator] Updating incident {0} dcfs_totalprojectedbenefit = {1:C}",
                incidentId, totalAmount);

            Entity update = new Entity(ColaConstants.IncidentEntity, incidentId);
            update[ColaConstants.TotalProjectedBenefitField] = new Money(totalAmount);
            orgService.Update(update);

            tracingService.Trace("[ColaCalculator] Incident total benefit updated successfully.");
        }
    }
}
