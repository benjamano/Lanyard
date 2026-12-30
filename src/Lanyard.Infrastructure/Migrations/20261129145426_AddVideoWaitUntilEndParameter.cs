using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <summary>
    /// Adds the "Wait Until Video Ends" switch to the built-in "Play a Video" step template, and
    /// gives every existing Play a Video step the value "false" so the switch shows in the step
    /// editor (it only draws parameters a step has a value row for) and the step keeps playing
    /// for its fixed time as before. Data only, no schema change; idempotent like the other
    /// template seeds.
    /// </summary>
    public partial class AddVideoWaitUntilEndParameter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                INSERT INTO ""ProjectionProgramStepTemplateParameters"" (""Id"", ""Name"", ""Description"", ""DataType"", ""IsRequired"", ""IsActive"", ""TemplateId"")
                SELECT gen_random_uuid(), 'Wait Until Video Ends', 'Stay on this step until the video finishes, then move on. Overrides ShouldRepeat, because a repeating video never finishes.', 'Boolean', FALSE, TRUE, t.""Id""
                FROM ""ProjectionProgramStepTemplates"" t
                WHERE t.""Name"" = 'Play a Video'
                  AND NOT EXISTS (
                      SELECT 1 FROM ""ProjectionProgramStepTemplateParameters"" p
                      WHERE p.""TemplateId"" = t.""Id"" AND p.""Name"" = 'Wait Until Video Ends');

                INSERT INTO ""ProjectionProgramParameterValue"" (""Id"", ""ProjectionProgramStepId"", ""ParameterId"", ""Value"")
                SELECT gen_random_uuid(), s.""Id"", p.""Id"", 'false'
                FROM ""ProjectionProgramSteps"" s
                JOIN ""ProjectionProgramStepTemplateParameters"" p
                  ON p.""TemplateId"" = s.""TemplateId"" AND p.""Name"" = 'Wait Until Video Ends'
                WHERE NOT EXISTS (
                    SELECT 1 FROM ""ProjectionProgramParameterValue"" v
                    WHERE v.""ProjectionProgramStepId"" = s.""Id"" AND v.""ParameterId"" = p.""Id"");
            ");
        }

        /// <inheritdoc />
        /// <remarks>
        /// Removes the switch and every step's value for it; those steps go back to playing for
        /// their fixed time.
        /// </remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                DELETE FROM ""ProjectionProgramParameterValue""
                WHERE ""ParameterId"" IN (
                    SELECT p.""Id"" FROM ""ProjectionProgramStepTemplateParameters"" p
                    JOIN ""ProjectionProgramStepTemplates"" t ON t.""Id"" = p.""TemplateId""
                    WHERE t.""Name"" = 'Play a Video' AND p.""Name"" = 'Wait Until Video Ends');

                DELETE FROM ""ProjectionProgramStepTemplateParameters""
                WHERE ""Name"" = 'Wait Until Video Ends'
                  AND ""TemplateId"" IN (SELECT ""Id"" FROM ""ProjectionProgramStepTemplates"" WHERE ""Name"" = 'Play a Video');
            ");
        }
    }
}
