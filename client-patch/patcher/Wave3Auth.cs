using System;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WemobaPatcher
{
    public static partial class Program
    {
        private static MethodDefinition AccountMethod(TypeDefinition type, string name, string arg,
            bool isStatic = false, string result = "System.Void")
        {
            MethodDefinition match = null;
            string signature = result + " " + type.FullName + "::" + name + "(" + arg + ")";
            foreach (MethodDefinition method in type.Methods)
            {
                if (method.FullName != signature || method.IsStatic != isStatic ||
                    method.DeclaringType != type || !method.HasBody || method.HasGenericParameters) continue;
                if (match != null) throw new InvalidOperationException("Duplicate " + signature);
                match = method;
            }
            if (match == null) throw new InvalidOperationException("Missing " + signature);
            return match;
        }

        private static void AccountTail(ModuleDefinition mod, MethodDefinition target, TypeDefinition auth, string name)
        {
            int count = 0;
            foreach (Instruction ins in target.Body.Instructions)
                if (ins.OpCode == OpCodes.Ret) count++;
            if (count != 1) throw new InvalidOperationException("Expected one return in " + target.FullName);
            MethodReference hook = mod.ImportReference(AccountMethod(auth, name, "LoginCtrl", true));
            InsertBeforeEveryRet(target, hook, LoginArgument);
        }

        private static Instruction[] LoginArgument(ILProcessor il)
        {
            return new Instruction[] { il.Create(OpCodes.Ldarg_0) };
        }

        private static void AccountGuard(ModuleDefinition mod, MethodDefinition target, TypeDefinition auth, string name)
        {
            bool passController = target.DeclaringType.FullName == "LoginCtrl";
            MethodReference hook = mod.ImportReference(AccountMethod(auth, name,
                passController ? "LoginCtrl" : "", true, "System.Boolean"));
            ILProcessor il = target.Body.GetILProcessor();
            Instruction first = target.Body.Instructions[0];
            if (passController) il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, hook));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
        }

        private static void ApplyAccountLogin(ModuleDefinition mod, TypeDefinition login, TypeDefinition auth)
        {
            foreach (string name in new string[] { "guestLoginClick", "OnConfirmGuestNotice",
                         "qqLoginClick", "weixinLoginClick", "devLoginClick" })
            {
                MethodDefinition method = AccountMethod(login, name,
                    name == "OnConfirmGuestNotice" ? "System.Int32" : "UnityEngine.GameObject");
                method.Body = new MethodBody(method);
                method.Body.GetILProcessor().Emit(OpCodes.Ret);
            }
            AccountGuard(mod, AccountMethod(login, "OnDevMode", ""), auth, "Prepare");
            AccountGuard(mod, AccountMethod(login, "enterGameOnClick", "UnityEngine.GameObject"), auth, "Enter");
            AccountGuard(mod, AccountMethod(RequireType(mod, "UILoginLogic"), "OnLoginResult", "System.Boolean"),
                auth, "CanEnterLobby");
            AccountTail(mod, AccountMethod(login, "OnShow", "System.Object"), auth, "Refresh");
            AccountTail(mod, AccountMethod(login, "returnToLoginUI", ""), auth, "ReturnToLogin");
            AccountTail(mod, AccountMethod(login, "loginSuccessUpdateUI", ""), auth, "Refresh");
            AccountTail(mod, AccountMethod(login, "Update", ""), auth, "Tick");
            MethodDefinition logout = AccountMethod(RequireType(mod, "LoginMgr"), "Logout", "", true);
            ILProcessor il = logout.Body.GetILProcessor();
            il.InsertBefore(logout.Body.Instructions[0],
                il.Create(OpCodes.Call, mod.ImportReference(AccountMethod(auth, "Logout", "", true))));
            Console.WriteLine("[WemobaPatcher] Wave 3B account login guards and NGUI callbacks applied.");
        }
    }
}
