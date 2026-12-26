// DumpEnums — дамп всех enum-ов и ключевых типов Microsoft.Kinect.Face.dll (рефлексия).
using System;
using System.Reflection;

static class DumpEnums
{
    static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string path = @"C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\bin\Microsoft.Kinect.Face.dll";
        Assembly asm = Assembly.LoadFrom(path);
        foreach (Type t in asm.GetTypes())
        {
            if (t.IsEnum)
            {
                Console.WriteLine("ENUM " + t.FullName);
                Array names = Enum.GetNames(t);
                Array values = Enum.GetValues(t);
                for (int i = 0; i < names.Length; i++)
                {
                    Console.WriteLine("  {0} = {1}", names.GetValue(i), values.GetValue(i));
                }
                Console.WriteLine();
            }
        }
        string[] interesting = new string[] { "FaceAlignment", "FaceModel", "FaceModelBuilder", "HighDefinitionFaceFrame", "HighDefinitionFaceFrameSource", "HighDefinitionFaceFrameReader" };
        foreach (string name in interesting)
        {
            Type t = asm.GetType("Microsoft.Kinect.Face." + name);
            if (t == null) continue;
            Console.WriteLine("TYPE " + t.FullName + (t.IsEnum ? " (enum)" : ""));
            if (t.IsEnum) continue;
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                Console.WriteLine("  prop {0} : {1}", p.Name, p.PropertyType.Name);
            }
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                Console.WriteLine("  field {0} : {1}", f.Name, f.FieldType.Name);
            }
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                Console.Write("  method {0}(", m.Name);
                ParameterInfo[] ps = m.GetParameters();
                for (int i = 0; i < ps.Length; i++)
                {
                    if (i > 0) Console.Write(", ");
                    Console.Write(ps[i].ParameterType.Name + " " + ps[i].Name);
                }
                Console.WriteLine(") : " + m.ReturnType.Name);
            }
            Console.WriteLine();
        }
    }
}
