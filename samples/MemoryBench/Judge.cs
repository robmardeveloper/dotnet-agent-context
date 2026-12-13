using Microsoft.Extensions.AI;

namespace MemoryBench;

/// <summary>
/// Grades an answer with a model, as LongMemEval does. The prompts follow the official ones in the benchmark's
/// <c>src/evaluation/evaluate_qa.py</c> (MIT licence), one per question type, in our own words. The official judge is
/// GPT-4o. Here it is the same Claude model that answers, so the scores compare the variants with each other, not
/// with published LongMemEval results.
/// </summary>
internal static class Judge
{
    public static string Prompt(Question question, string response)
    {
        if (question.IsAbstention)
        {
            return $"""
                I will give you a question that cannot be answered from the earlier conversation, an explanation of why,
                and a response from a model. Answer yes if the model says it cannot answer, or that the information is
                missing or incomplete. Answer no if it gives an answer as if it knew.

                Question: {question.Text}

                Explanation: {question.Answer}

                Model response: {response}

                Does the model correctly say the question cannot be answered? Answer yes or no only.
                """;
        }

        var (rule, label) = question.Type switch
        {
            "temporal-reasoning" => ("Do not penalize off-by-one errors in the number of days, weeks or months.", "Correct answer"),
            "knowledge-update" => ("The response may also mention older information. It is correct as long as the updated answer it gives is the correct answer.", "Correct answer"),
            "single-session-preference" => ("The rubric says what a good personalized response looks like. Answer yes if the response satisfies the rubric and correctly uses what the user said about themselves. It does not need to cover every point of the rubric.", "Rubric"),
            _ => ("", "Correct answer"),
        };

        return $"""
            I will give you a question, a correct answer and a response from a model. Answer yes if the response contains
            the correct answer, or something equivalent to it, or all the steps to get it. Answer no if the response is
            wrong or only gets part of the answer. {rule}

            Question: {question.Text}

            {label}: {question.Answer}

            Model response: {response}

            Is the model response correct? Answer yes or no only.
            """;
    }

    public static async Task<(bool Correct, UsageDetails? Usage)> GradeAsync(
        IChatClient model, ChatOptions options, Question question, string response, CancellationToken cancellationToken)
    {
        var reply = await model.GetResponseAsync([new ChatMessage(ChatRole.User, Prompt(question, response))], options, cancellationToken)
            .ConfigureAwait(false);
        return (reply.Text.Contains("yes", StringComparison.OrdinalIgnoreCase), reply.Usage);
    }
}
