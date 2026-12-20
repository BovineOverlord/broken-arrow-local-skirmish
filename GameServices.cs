using System;
using System.Collections.Generic;
using Il2CppBrokenArrow.Client.Ecs.Controllers;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppVContainer;
using Il2CppVContainer.Unity;
using MelonLoader;

namespace BALocalSkirmish
{
    // Game 1.5.1 removed the static Session.TryGetService<T> locator. Services now live in the
    // VContainer scopes, so they are looked up there: the running battle's container first, then the
    // current scene's scope, then the root scope.
    internal static class GameServices
    {
        static readonly HashSet<string> reported = new HashSet<string>();

        public static T Get<T>() where T : Il2CppObjectBase
        {
            var type = Il2CppType.Of<T>();
            foreach (var resolver in Resolvers())
            {
                try
                {
                    if (resolver.TryResolve(type, out var obj, null) && obj != null)
                    {
                        var typed = obj.TryCast<T>();
                        if (typed != null) return typed;
                    }
                }
                catch { /* try the next container */ }
            }
            if (reported.Add(typeof(T).Name))
                MelonLogger.Warning($"[LocalSkirmish] Service {typeof(T).Name} is not registered in any reachable container.");
            return null;
        }

        static List<IObjectResolver> Resolvers()
        {
            var list = new List<IObjectResolver>();
            try { if (GameController.IsInstanceAlive) { var r = GameController.Instance?._resolver; if (r != null) list.Add(r); } } catch { }
            try { var r = LifetimeScope.Find<LifetimeScope>()?.Container; if (r != null) list.Add(r); } catch { }
            try { var r = VContainerSettings.rootLifetimeScopeInstance?.Container; if (r != null) list.Add(r); } catch { }
            return list;
        }
    }
}
