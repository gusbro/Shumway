using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Single-threaded compat shims (the reference systems' surface):
/// <c>with_mutex/2</c> + mutex no-ops, message queues as FIFO buffers,
/// <c>must_be/2</c>, <c>print_message/2</c>, and <c>module_property/2</c>.</summary>
public sealed class ShimPredicatesTests
{
    [Fact]
    public void WithMutex_RunsGoalOnce()
    {
        var e = new PrologEngine();
        Assert.True(e.Query("with_mutex(m, X = 42), X == 42.").Success);
        // Committed to the first solution (once/1 semantics).
        int n = 0;
        foreach (var _ in e.QueryAll("with_mutex(m, member(X, [1,2,3])).")) n++;
        Assert.Equal(1, n);
    }

    [Fact]
    public void MutexNoOps_Succeed()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            "mutex_create(M), mutex_lock(M), mutex_unlock(M), mutex_destroy(M).").Success);
    }

    [Fact]
    public void MessageQueue_IsFifo()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            "message_queue_create(Q), "
            + "thread_send_message(Q, a), thread_send_message(Q, b), "
            + "thread_get_message(Q, X), thread_get_message(Q, Y), "
            + "X == a, Y == b.").Success);
    }

    [Fact]
    public void MessageQueue_PeekLeavesMessage()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            "message_queue_create(Q), thread_send_message(Q, hello), "
            + "thread_peek_message(Q, hello), thread_get_message(Q, hello).").Success);
    }

    [Fact]
    public void MessageQueue_EmptyGetFails()
    {
        var e = new PrologEngine();
        Assert.False(e.Query(
            "message_queue_create(Q), thread_get_message(Q, _).").Success);
    }

    [Fact]
    public void MessageQueue_FreshIdsAreDistinct()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            "message_queue_create(Q1), message_queue_create(Q2), Q1 \\== Q2.").Success);
        // a fresh id is never a queue the program named
        Assert.True(e.Query(
            @"message_queue_create('$mq_q_3'), message_queue_create(Q), Q \== '$mq_q_3'.").Success);
    }

    [Fact]
    public void MessageQueue_GetTakesOneMessage_AndLeavesNoAlternative()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            @"message_queue_create(Q), thread_send_message(Q, a), thread_send_message(Q, b),
              findall(M, thread_get_message(Q, M), L), L == [a],
              findall(M, thread_get_message(Q, M), L2), L2 == [b].").Success);
    }

    [Fact]
    public void MessageQueue_GetTakesTheFirstMessageThatUnifies()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            @"message_queue_create(Q),
              thread_send_message(Q, f(1)), thread_send_message(Q, g(2)), thread_send_message(Q, f(3)),
              thread_get_message(Q, g(X)), X == 2,
              thread_get_message(Q, A), thread_get_message(Q, B), A == f(1), B == f(3).").Success);
    }

    /// <summary>A loop that drains a queue by failure and sends to it again
    /// takes one message. Under arity_compat a retract left open would get
    /// back each message it sent, and the loop would never end (the count
    /// stops it at 100 here).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessageQueue_ADrainByFailureThatSendsAgain_Ends(bool arity)
    {
        var e = new PrologEngine();
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        Assert.True(e.Query(
            @"message_queue_create(Q), nb_setval(n, 0),
              thread_send_message(Q, 1), thread_send_message(Q, 2),
              (   thread_get_message(Q, M), nb_getval(n, N), N1 is N + 1, nb_setval(n, N1),
                  N1 < 100, thread_send_message(Q, M), fail
              ;   true
              ),
              nb_getval(n, C), C == 1,
              thread_get_message(Q, X), thread_get_message(Q, Y), X == 2, Y == 1.").Success);
    }

    [Fact]
    public void MessageQueue_PeekGivesTheFirstMessageThatUnifies_AndKeepsIt()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            @"message_queue_create(Q), thread_send_message(Q, f(1)), thread_send_message(Q, g(2)),
              thread_peek_message(Q, g(X)), X == 2,
              findall(M, thread_peek_message(Q, M), L), L == [f(1)],
              thread_get_message(Q, f(_)), thread_get_message(Q, g(_)).").Success);
    }

    [Fact]
    public void MessageQueue_KeepsACopyOfTheMessage()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            @"message_queue_create(Q), thread_send_message(Q, f(A, A, _)), A = 1,
              thread_get_message(Q, M), M = f(X, Y, _), var(X), X == Y.").Success);
    }

    [Fact]
    public void MessageQueue_NamedByAnAtomOrAnAlias()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            @"message_queue_create(q), thread_send_message(q, x), thread_get_message(q, X), X == x.").Success);
        // the last alias option names the queue; an option it does not know is ignored
        Assert.True(e.Query(
            @"message_queue_create(Q, [foo, alias(q1), alias(q2)]), Q == q2,
              thread_send_message(q2, x), thread_get_message(q2, x),
              catch(thread_send_message(q1, x), error(E, _), true),
              E == existence_error(message_queue, q1).").Success);
        // without an alias the queue is a fresh one
        Assert.True(e.Query(
            @"message_queue_create(Q, [max_size(2)]), atom(Q), Q \== q2,
              thread_send_message(Q, a), thread_get_message(Q, a).").Success);
        // a destroyed queue takes its messages with it, and its name is free again
        Assert.True(e.Query(
            @"thread_send_message(q, a), message_queue_destroy(q),
              catch(thread_get_message(q, _), error(E, _), true), E == existence_error(message_queue, q),
              message_queue_create(q), \+ thread_peek_message(q, _).").Success);
    }

    public static TheoryData<string, string> QueueErrors() => new()
    {
        { "thread_get_message(_, _)", "instantiation_error" },
        { "thread_send_message(_, a)", "instantiation_error" },
        { "thread_peek_message(_, _)", "instantiation_error" },
        { "message_queue_destroy(_)", "instantiation_error" },
        { "thread_get_message(nosuchq, _)", "existence_error(message_queue, nosuchq)" },
        { "thread_send_message(nosuchq, a)", "existence_error(message_queue, nosuchq)" },
        { "thread_send_message(nosuchq, a, [])", "existence_error(message_queue, nosuchq)" },
        { "thread_peek_message(nosuchq, _)", "existence_error(message_queue, nosuchq)" },
        { "message_queue_destroy(nosuchq)", "existence_error(message_queue, nosuchq)" },
        { "message_queue_create(q), message_queue_destroy(q), message_queue_destroy(q)",
          "existence_error(message_queue, q)" },
        { "thread_get_message(f(x), _)", "type_error(message_queue, f(x))" },
        { "thread_send_message(f(x), a)", "type_error(message_queue, f(x))" },
        { "message_queue_create(f(x))", "type_error(message_queue, f(x))" },
        { "message_queue_create(1)", "type_error(message_queue, 1)" },
        { "message_queue_create(q), message_queue_create(q)", "permission_error(create, message_queue, q)" },
        { "message_queue_create(q, [])", "type_error(variable, q)" },
        { "message_queue_create(_, _)", "instantiation_error" },
        { "message_queue_create(_, [a|_])", "instantiation_error" },
        { "message_queue_create(_, [_])", "instantiation_error" },
        { "message_queue_create(_, foo)", "type_error(list, foo)" },
        { "message_queue_create(_, [a|foo])", "type_error(list, [a|foo])" },
        { "message_queue_create(_, [alias(_)])", "instantiation_error" },
        { "message_queue_create(_, [alias(1)])", "type_error(atom, 1)" },
        { "message_queue_create(_, [alias(q)]), message_queue_create(_, [alias(q)])",
          "permission_error(create, message_queue, q)" },
        { "message_queue_create(q), message_queue_create(_, [alias(q)])",
          "permission_error(create, message_queue, q)" },
        { "message_queue_create(Q), thread_send_message(Q, a, foo)", "type_error(list, foo)" },
        { "message_queue_create(Q), thread_send_message(Q, a, [_])", "instantiation_error" },
    };

    [Theory]
    [MemberData(nameof(QueueErrors))]
    public void MessageQueue_RaisesTheReferenceSystemsErrors(string goal, string error)
    {
        var e = new PrologEngine();
        Assert.True(e.Query($"catch(({goal}), error(E, _), true), E == {error}.").Success,
            $"{goal} should raise {error}");
    }

    [Fact]
    public void MessageQueue_ErrorNamesThePredicate()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            @"catch(thread_get_message(nosuchq, _), error(_, C), true), C == thread_get_message/2.").Success);
        Assert.True(e.Query(
            @"catch(message_queue_create(_, foo), error(_, C), true), C == message_queue_create/2.").Success);
    }

    [Fact]
    public void MustBe_KnowsPairTermAndType()
    {
        // The three names both of the systems this predicate answers to have
        // and this one did not, so a program porting a check met a
        // domain_error about the check itself. `pair` has a caller here:
        // keysort/2 is what reports type_error(pair, _).
        var e = new PrologEngine();
        Assert.True(e.Query("must_be(pair, a-b).").Success);
        Assert.True(e.Query(
            "catch(must_be(pair, foo), error(type_error(pair, foo), _), true).").Success);
        Assert.True(e.Query(
            "catch(must_be(pair, _), error(instantiation_error, _), true).").Success);
        Assert.True(e.Query(
            "catch(keysort([1/a], _), error(type_error(pair, 1/a), _), true).").Success);
    }

    [Fact]
    public void MustBe_TermIsATermThatIsFullyKnown()
    {
        // Not "any term", which would never say no: a term still open is
        // insufficiently instantiated, and a rational one is the wrong type.
        var e = new PrologEngine();
        Assert.True(e.Query("must_be(term, f(a, b)).").Success);
        Assert.True(e.Query(
            "catch(must_be(term, f(_)), error(instantiation_error, _), true).").Success);
        Assert.True(e.Query(
            "X = f(X), catch(must_be(term, X), error(type_error(term, _), _), true).")
            .Success);
        // can_be/2 asks the weaker question, so an open term is admissible,
        // and so is anything at all that is still unbound. What can never
        // become a pair is refused all the same.
        Assert.True(e.Query("can_be(term, f(_)), can_be(pair, _), can_be(pair, _-_).")
            .Success);
        Assert.True(e.Query(
            "catch(can_be(pair, foo), error(type_error(pair, foo), _), true).").Success);
        Assert.True(e.Query(
            "X = f(X), catch(can_be(term, X), error(type_error(term, _), _), true).")
            .Success);
    }

    [Fact]
    public void MustBe_TypeIsANameMustBeKnows()
    {
        // What makes the check's own first argument checkable, which is the
        // point of having the name at all.
        var e = new PrologEngine();
        Assert.True(e.Query("must_be(type, integer), must_be(type, pair).").Success);
        Assert.True(e.Query("must_be(type, not_less_than_zero).").Success);
        Assert.True(e.Query(
            "catch(must_be(type, no_such_type), error(type_error(type, no_such_type), _), "
            + "true).").Success);
        // ...and a name it does not know is still refused wherever it appears.
        Assert.True(e.Query(
            "catch(must_be(no_such_type, 1), "
            + "error(domain_error(must_be_type, no_such_type), _), true).").Success);
    }

    [Fact]
    public void MustBe_AcceptsMatchingType()
    {
        var e = new PrologEngine();
        Assert.True(e.Query("must_be(integer, 5).").Success);
        Assert.True(e.Query("must_be(atom, foo).").Success);
        Assert.True(e.Query("must_be(list, [1,2,3]).").Success);
        Assert.True(e.Query("must_be(positive_integer, 3).").Success);
        Assert.True(e.Query("must_be(boolean, true).").Success);
        Assert.True(e.Query("must_be(var, _).").Success);
    }

    [Fact]
    public void MustBe_ThrowsTypeError()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(integer, foo), error(type_error(integer, foo), _), true).").Success);
    }

    [Fact]
    public void MustBe_ThrowsInstantiationError()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(integer, _), error(instantiation_error, _), true).").Success);
    }

    [Fact]
    public void MustBe_DomainNameRaisesADomainError()
    {
        // Issue #40 (UWN): not_less_than_zero is an element of ValidDomain
        // (7.12.2 c), not a type, so calling the value's type wrong was.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(can_be(not_less_than_zero, -1), E, true), "
          + "E == error(domain_error(not_less_than_zero, -1), can_be/2).").Success);
        Assert.True(e.Query(
            "catch(must_be(not_less_than_zero, -1), E, true), "
          + "E == error(domain_error(not_less_than_zero, -1), must_be/2).").Success);
        Assert.True(e.Query("must_be(not_less_than_zero, 0).").Success);
    }

    [Fact]
    public void MustBe_TheTypeIsCheckedBeforeTheDomain()
    {
        // The order 7.12.2 itself takes: atom_length(_, foo) is a type error,
        // atom_length(_, -1) a domain error. A domain is a subset of a type,
        // so a culprit that is not even the right type never reaches it.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(not_less_than_zero, foo), error(type_error(integer, foo), _), true).")
            .Success);
        Assert.True(e.Query(
            "catch(must_be(operator_priority, foo), error(type_error(integer, foo), _), true).")
            .Success);
        Assert.True(e.Query(
            "catch(must_be(not_empty_list, foo), error(type_error(list, foo), _), true).")
            .Success);
    }

    [Fact]
    public void MustBe_TheOtherDomainNames()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(operator_priority, 2000), "
          + "error(domain_error(operator_priority, 2000), _), true), "
          + "catch(must_be(operator_specifier, zzz), "
          + "error(domain_error(operator_specifier, zzz), _), true), "
          + "catch(must_be(io_mode, sideways), error(domain_error(io_mode, sideways), _), true), "
          + "catch(must_be(not_empty_list, []), error(domain_error(not_empty_list, []), _), true), "
          + "catch(must_be(oneof([a,b]), c), error(domain_error(oneof([a,b]), c), _), true).")
            .Success);
        Assert.True(e.Query(
            "must_be(operator_priority, 1200), must_be(operator_specifier, xfx), "
          + "must_be(io_mode, append), must_be(not_empty_list, [q]), "
          + "must_be(oneof([a,b]), b).").Success);
    }

    [Fact]
    public void MustBe_NonnegIsTheShortNameForTheIsoDomain()
    {
        // The check gets the name we would pick; the error keeps the one
        // 7.12.2 fixes, since that is the term a caller matches on.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(nonneg, -1), error(domain_error(not_less_than_zero, -1), _), true).")
            .Success);
    }

    [Fact]
    public void MustBe_ByteAndCharacterStayTypeErrors()
    {
        // Both are elements of ValidType (7.12.2 b) even though each is a
        // range: put_byte(S, 300) is the standard's own type_error(byte, 300).
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(byte, 300), error(type_error(byte, 300), _), true), "
          + "catch(must_be(character, ab), error(type_error(character, ab), _), true), "
          + "catch(must_be(predicate_indicator, foo), "
          + "error(type_error(predicate_indicator, foo), _), true).").Success);
        Assert.True(e.Query(
            "must_be(byte, 255), must_be(in_byte, -1), must_be(character, a), "
          + "must_be(in_character, end_of_file), must_be(predicate_indicator, foo/2).").Success);
    }

    [Fact]
    public void MustBe_AnUnknownNameIsNotAVerdictOnTheValue()
    {
        // Reporting type_error(no_such_check, x) says x is the wrong thing.
        // What is wrong is the check that was asked for — and it is wrong
        // whatever the value looks like, so it outranks even the unbound
        // value that would otherwise pass can_be or raise instantiation.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(no_such_check, x), "
          + "error(domain_error(must_be_type, no_such_check), _), true), "
          + "catch(must_be(no_such_check, _), "
          + "error(domain_error(must_be_type, no_such_check), _), true), "
          + "catch(can_be(no_such_check, _), "
          + "error(domain_error(must_be_type, no_such_check), _), true).").Success);
        Assert.True(e.Query(
            "catch(must_be(_, x), error(instantiation_error, _), true), "
          + "catch(can_be(_, x), error(instantiation_error, _), true).").Success);
    }

    [Fact]
    public void MustBe_APartialListIsInsufficientNotWrong()
    {
        // The reading every §8 builtin takes (atom_chars, number_codes, ...):
        // an open tail is instantiation_error, but only while the elements
        // already there are compatible — a wrong element is refutable now.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(list, [a|_]), error(instantiation_error, _), true), "
          + "catch(must_be(not_empty_list, [a|_]), error(instantiation_error, _), true), "
          + "catch(must_be(chars, [a|_]), error(instantiation_error, _), true), "
          + "catch(must_be(codes, [0'a|_]), error(instantiation_error, _), true).").Success);
        Assert.True(e.Query(
            "catch(must_be(chars, [1|_]), error(type_error(chars, [1|_]), _), true), "
          + "catch(must_be(list, [a|b]), error(type_error(list, [a|b]), _), true).").Success);
    }

    [Fact]
    public void MustBe_VarWantedGetsUninstantiationError()
    {
        // "Shall be a variable" has its own error term: no term is the type
        // "variable", so type_error(var, foo) misdescribes the failure.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "catch(must_be(var, foo), error(uninstantiation_error(foo), _), true).").Success);
        Assert.True(e.Query("must_be(var, _).").Success);
    }

    [Fact]
    public void CanBe_AdmitsWhatCouldStillBecomeAList()
    {
        // The whole difference from must_be: a term not yet refutable passes.
        var e = new PrologEngine();
        Assert.True(e.Query("can_be(list, [a|_]).").Success);
        Assert.True(e.Query("can_be(integer, _), can_be(not_less_than_zero, _).").Success);
        Assert.True(e.Query("can_be(chars, [a,b|_]), can_be(codes, [0'a|_]).").Success);
        // What can never become one still raises, and a proper list still passes.
        Assert.True(e.Query(
            "catch(can_be(list, [a|b]), error(type_error(list, [a|b]), _), true).").Success);
        Assert.True(e.Query("can_be(list, [a,b]).").Success);
        // A cyclic spine has no open tail to reach: refused, not walked.
        Assert.True(e.Query(
            "X = [a|X], catch(can_be(list, X), error(type_error(list, _), _), true).").Success);
    }

    [Fact]
    public void SkipMaxList_StopsAtAnOpenTail()
    {
        // It bound the open tail to a fresh cons and walked into the list it
        // had just made. Its own contract is to stop at a non-cons tail.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "'$skip_max_list'(N, _, [a,b|T], Tail), N == 2, Tail == T, var(Tail).").Success);
    }

    [Fact]
    public void PrintMessage_SilentSucceeds()
    {
        var e = new PrologEngine();
        Assert.True(e.Query("print_message(silent, anything).").Success);
        // Non-silent kinds also succeed (best-effort render to user_error).
        Assert.True(e.Query("print_message(informational, format('~w', [hi])).").Success);
    }

    [Fact]
    public void ModuleProperty_Exports()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- module(mymod, [foo/1, bar/2]).
            foo(1).
            bar(a, b).
            """);
        // exports/1 lists the module's exported indicators.
        Assert.True(e.Query("module_property(mymod, exports(Es)), memberchk(foo/1, Es).").Success);
        Assert.True(e.Query("module_property(mymod, exports(Es)), memberchk(bar/2, Es).").Success);
    }

    [Fact]
    public void ModuleProperty_Class()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- module(mymod, [foo/1]).
            foo(1).
            """);
        Assert.True(e.Query("module_property(mymod, class(library)).").Success);
        Assert.True(e.Query("module_property(user, class(user)).").Success);
    }

    [Fact]
    public void ModuleProperty_UnknownModuleFails()
    {
        var e = new PrologEngine();
        Assert.False(e.Query("module_property(no_such_module, exports(_)).").Success);
    }

    [Fact]
    public void ModuleProperty_EnumeratesModules()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- module(mymod, [foo/1]).
            foo(1).
            """);
        // Unbound module: backtracks over loaded modules, binding the class of
        // each. mymod must appear as a library-class module.
        Assert.True(e.Query("module_property(M, class(library)), M == mymod.").Success);
    }
}
