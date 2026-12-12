using Shumway.Core;
using Shumway.Interpreter;
using Xunit;

namespace Shumway.Tests.Interpreter;

/// <summary>ADR-041: <c>enter_dynamic</c> asks the host's selection hook where
/// the call goes. Since the clause selection amendment the hook may build the
/// predicate's snapshot index at that call, appending to the program.</summary>
public class EnterDynamicSelectionTests
{
    [Fact]
    public void ASelectionThatAppendsCode_IsRunFromTheProgramItGrew()
    {
        // enter_dynamic; execute 0, in an array with no room left: the code the
        // hook appends moves the program to a larger one.
        var code = new byte[6];
        code[0] = (byte)Opcode.EnterDynamic;
        code[1] = (byte)Opcode.Execute;
        BytecodeIO.WriteInt32(code, 2, 0);
        var engine = new Activation { CurrentProgram = code };
        engine.SetInitialProgramLength(code.Length);
        int appended = -1;
        engine.DynChainSelect = (e, pc) =>
        {
            appended = e.AppendCode(new[] { (byte)Opcode.Halt });
            e.BumpProgramGeneration();
            return appended;
        };
        var interp = new BytecodeInterpreter(engine);

        Assert.Equal(InterpreterResult.Halted, interp.Run(engine.GetProgramView(), 0));
        Assert.Equal(code.Length, appended);
        Assert.NotSame(code, engine.CurrentProgram);
    }
}
