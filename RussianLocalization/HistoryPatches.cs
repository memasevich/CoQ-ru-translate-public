using HarmonyLib;
using HistoryKit;
using System;

namespace RussianLocalization
{
    // 2026-12-11: защита spice-дерева истории от перевода.
    // HistoryKit использует результат ExpandQuery как КЛЮЧ узла (wealth, 2D-grid,
    // collapsed government...), а наши хуки перевода (ReplaceBuilder.ToString)
    // превращали его в русский текст — генерация мира падала с
    // "spice reference ... wasn't a node".
    // Пока выполняется ExpandQuery, общий постфикс перевода не работает.
    public static class SpiceExpansionGuard
    {
        [ThreadStatic] private static int _depth;

        public static bool Active => _depth > 0;

        public static int Depth => _depth;

        public static void Reset()
        {
            _depth = 0;
        }

        public static void Enter()
        {
            _depth++;
        }

        public static void Exit()
        {
            if (_depth > 0) _depth--;
        }
    }

    public static class SpiceGuardPatch
    {
        public static void Prefix()
        {
            SpiceExpansionGuard.Enter();
        }

        public static Exception Finalizer(Exception __exception)
        {
            SpiceExpansionGuard.Exit();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(HistoricStringExpander), "ExpandQuery")]
    public static class HistoricStringExpander_ExpandQuery_Patch
    {
        public static void Prefix(ref string query, out MorphCase? __state)
        {
            SpiceExpansionGuard.Enter();
            __state = null;
            if (string.IsNullOrEmpty(query) || !TranslationEngine.Initialized || !TranslationEngine.IsEnabled) return;
            if (query.Contains("@") || query.IndexOf("spice", StringComparison.OrdinalIgnoreCase) >= 0) return;

            string inner = query;
            // Скобки снимаем только когда закрывающая реально есть: для "<" или "<abc"
            // прежний Substring(1, Length - 2) давал ArgumentOutOfRangeException / тихую порчу.
            bool hasBrackets = inner.Length >= 2 && inner[0] == '<' && inner[inner.Length - 1] == '>';
            if (hasBrackets)
            {
                inner = inner.Substring(1, inner.Length - 2);
            }

            if (inner.EndsWith(".nom", StringComparison.OrdinalIgnoreCase))
            {
                __state = MorphCase.Nom;
                inner = inner.Substring(0, inner.Length - 4);
            }
            else if (inner.EndsWith(".gen", StringComparison.OrdinalIgnoreCase))
            {
                __state = MorphCase.Gen;
                inner = inner.Substring(0, inner.Length - 4);
            }
            else if (inner.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
            {
                __state = MorphCase.Dat;
                inner = inner.Substring(0, inner.Length - 4);
            }
            else if (inner.EndsWith(".acc", StringComparison.OrdinalIgnoreCase))
            {
                __state = MorphCase.Acc;
                inner = inner.Substring(0, inner.Length - 4);
            }
            else if (inner.EndsWith(".ins", StringComparison.OrdinalIgnoreCase))
            {
                __state = MorphCase.Ins;
                inner = inner.Substring(0, inner.Length - 4);
            }
            else if (inner.EndsWith(".prep", StringComparison.OrdinalIgnoreCase))
            {
                __state = MorphCase.Prep;
                inner = inner.Substring(0, inner.Length - 5);
            }

            // Restore brackets if they existed so the original method processes it normally
            if (__state.HasValue)
            {
                if (hasBrackets)
                {
                    query = "<" + inner + ">";
                }
                else
                {
                    query = inner;
                }
            }
        }

        public static void Postfix(ref string __result, MorphCase? __state)
        {
            if (__state.HasValue && !string.IsNullOrEmpty(__result))
            {
                // Сначала переводим сгенерированное английское слово на русский
                string translated = TranslationEngine.Translate(__result);
                
                // Если не нашли перевод, пробуем склонять оригинал (авось уже по-русски)
                if (string.IsNullOrEmpty(translated)) 
                {
                    translated = __result;
                }

                // Затем склоняем в запрошенный падеж
                try
                {
                    __result = MorphologyService.Decline(translated, __state.Value);
                }
                catch (Exception ex)
                {
                    TranslationEngine.LogInfo("[RussianLocalization] Failed to decline history tag: " + ex.Message);
                }
            }
        }

        // Finalizer выполняется всегда (в т.ч. при исключении), поэтому глубина
        // SpiceExpansionGuard не «залипает» и не блокирует перевод навсегда.
        public static Exception Finalizer(Exception __exception)
        {
            SpiceExpansionGuard.Exit();
            return __exception;
        }
    }

    internal static class QuestWeddingText
    {
        private const string Query = "<spice.elements.entity$elements[random].weddingConditions.!random.capitalize>, ";
        private static readonly System.Collections.Generic.Dictionary<string,string> Phrases =
            new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
            {
                ["while reciting the properties of his favorite star"] = "Перечисляя свойства любимой звезды",
                ["while reciting his favorite treatise"] = "Читая наизусть любимый трактат",
                ["while reciting the properties of her favorite star"] = "Перечисляя свойства любимой звезды",
                ["while reciting her favorite treatise"] = "Читая наизусть любимый трактат",
                ["while reciting the properties of their favorite star"] = "Перечисляя свойства любимой звезды",
                ["while reciting their favorite treatise"] = "Читая наизусть любимый трактат",
                ["while reciting the properties of its favorite star"] = "Перечисляя свойства любимой звезды",
                ["while reciting its favorite treatise"] = "Читая наизусть любимый трактат",
                ["after abstaining from drinking water for two days"] = "После двух дней без воды",
                ["after abstaining from drinking water for three days"] = "После трёх дней без воды",
                ["after abstaining from drinking water for four days"] = "После четырёх дней без воды",
                ["after abstaining from drinking water for five days"] = "После пяти дней без воды",
                ["after abstaining from drinking water for six days"] = "После шести дней без воды",
                ["after abstaining from drinking water for seven days"] = "После семи дней без воды",
                ["after abstaining from drinking water for eight days"] = "После восьми дней без воды",
                ["after abstaining from drinking water for nine days"] = "После девяти дней без воды",
                ["after abstaining from drinking water for ten days"] = "После десяти дней без воды",
                ["in a cathedral of stained glass"] = "В соборе с витражами",
                ["in a hall of mirrors"] = "В зеркальном зале",
                ["inside a colossal prism"] = "Внутри исполинской призмы",
                ["during a torrential glass storm"] = "Во время буйной стеклянной бури",
                ["in a ceremony that lasted a full year"] = "На церемонии длиной в целый год",
                ["while stark naked in freezing temperatures"] = "Нагишом на морозе",
                ["after choosing a spouse at random"] = "После выбора супруга по жребию",
                ["while telecommuting"] = "Во время работы на расстоянии",
                ["upon the completion of a great pilgrimage"] = "По завершении великого паломничества",
                ["after murdering a foe with a hammer made of iron"] = "После того как враг был сражён железным молотом",
                ["after murdering a foe by choking the life out of her"] = "После того как удалось задушить врага",
                ["after murdering a foe by choking the life out of him"] = "После того как удалось задушить врага",
                ["after murdering a foe by choking the life out of them"] = "После того как удалось задушить врага",
                ["after murdering a foe by slaughtering his entire clan"] = "После гибели врага и всего его клана",
                ["after murdering a foe by slaughtering her entire clan"] = "После гибели врага и всего её клана",
                ["after murdering a foe by slaughtering their entire clan"] = "После гибели врага и всего клана",
            };
        private static readonly System.Collections.Generic.Dictionary<string,string> Materials =
            new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
            {
                ["glass"]="стекла", ["sand"]="песка", ["jewels"]="драгоценных камней", ["crystal"]="кристаллов",
                ["ruby"]="рубинов", ["sapphire"]="сапфиров", ["emerald"]="изумрудов", ["agate"]="агатов",
                ["jasper"]="яшмы", ["gemstones"]="самоцветов", ["peridot"]="хризолитов",
                ["stardust"]="звёздной пыли", ["meteorite"]="метеоритного камня", ["motes of light"]="искорок света", ["starlight"]="звёздного света",
                ["tiny gears"]="крошечных шестерёнок", ["time itself"]="самого времени", ["the fabric of time"]="ткани времени",
                ["salt"]="соли", ["briny water"]="рассола", ["ice"]="льда", ["snow"]="снега", ["frost"]="морозного инея", ["rime"]="изморози",
                ["ink"]="чернил", ["clockwork tools"]="заводных инструментов", ["data disks"]="дисков с данными",
                ["zetachrome"]="зетахрома", ["crysteel"]="кристальной стали", ["iron"]="железа", ["diamond"]="алмазов", ["bone"]="кости",
                ["chance itself"]="самой случайности", ["copper"]="меди", ["luck"]="удачи", ["fate"]="судьбы", ["silver"]="серебра", ["gold"]="золота", ["platinum"]="платины",
                ["wire"]="проволоки", ["silicon"]="кремния", ["circuits"]="микросхем", ["electric current"]="электрического тока", ["logic"]="логики",
                ["diodes"]="диодов", ["transistors"]="транзисторов", ["capacitors"]="конденсаторов", ["coils"]="катушек", ["vacuum tubes"]="электронных ламп",
                ["water"]="воды", ["farewells"]="прощаний", ["brick"]="кирпича", ["leather"]="кожи", ["wood"]="дерева",
                ["silk"]="шёлка", ["paper"]="бумаги", ["rope"]="верёвок", ["wind"]="ветра", ["canvas"]="парусины", ["campfire ashes"]="костровой золы",
            };
        private static readonly System.Collections.Generic.Dictionary<string,string> Decorations =
            new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
            {
                ["stardust"] = "звёздной пылью",
                ["meteorites"] = "метеоритами",
                ["motes of light"] = "искорками света",
                ["stars in a bottle"] = "звёздами в бутылках",
                ["telescopes"] = "телескопами",
                ["miniature clocks"] = "крошечными часами",
                ["forgotten seconds of one's life"] = "забытыми секундами жизни",
                ["hourglasses"] = "песочными часами",
                ["atomic clocks"] = "атомными часами",
                ["salt"] = "солью",
                ["brine"] = "рассолом",
                ["spices"] = "пряностями",
                ["leaves"] = "листьями",
                ["blocks of ice"] = "глыбами льда",
                ["miniature glaciers"] = "крошечными ледниками",
                ["snowflakes"] = "снежинками",
                ["icicles"] = "сосульками",
                ["quills"] = "писчими перьями",
                ["inkwells"] = "чернильницами",
                ["scrolls"] = "свитками",
                ["coins"] = "монетами",
                ["good omens"] = "добрыми знамениями",
                ["bad omens"] = "дурными знамениями",
                ["tokens"] = "жетонами",
                ["charms"] = "оберегами",
                ["vessels of the Fates"] = "сосудами Судеб",
                ["circuitboards"] = "печатными платами",
                ["circuits"] = "микросхемами",
                ["logic gates"] = "логическими вентилями",
                ["light bulbs"] = "лампочками",
                ["batteries"] = "батареями",
                ["vacuum tubes"] = "электронными лампами",
                ["oscilloscopes"] = "осциллографами",
                ["compasses"] = "компасами",
                ["altimeters"] = "высотомерами",
                ["astrolabes"] = "астролябиями",
                ["maps"] = "картами",
                ["sextants"] = "секстантами",
                ["bedrolls"] = "спальными скатками",
                ["journals"] = "путевыми дневниками",
                ["boats"] = "лодками",
                ["pairs of sandals"] = "парами сандалий",
                ["one-sided dice"] = "одногранными игральными костями",
                ["two-sided dice"] = "двугранными игральными костями",
                ["three-sided dice"] = "трёхгранными игральными костями",
                ["four-sided dice"] = "четырёхгранными игральными костями",
                ["five-sided dice"] = "пятигранными игральными костями",
                ["six-sided dice"] = "шестигранными игральными костями",
                ["seven-sided dice"] = "семигранными игральными костями",
                ["eight-sided dice"] = "восьмигранными игральными костями",
                ["nine-sided dice"] = "девятигранными игральными костями",
                ["ten-sided dice"] = "десятигранными игральными костями",
                ["twelve-sided dice"] = "двенадцатигранными игральными костями",
                ["twenty-sided dice"] = "двадцатигранными игральными костями",
                ["jewels"]="драгоценными камнями", ["rubies"]="рубинами", ["sapphires"]="сапфирами",
                ["emeralds"]="изумрудами", ["agates"]="агатами", ["jasper stones"]="кусками яшмы",
                ["gemstones"]="самоцветами", ["amethysts"]="аметистами", ["peridots"]="хризолитами",
                ["swords"]="мечами", ["guns"]="ружьями", ["maces"]="булавами", ["axes"]="топорами", ["iron gauntlets"]="железными латными перчатками",
                ["skulls"]="черепами", ["hammers"]="молотами", ["pummels"]="навершиями рукоятей", ["bones"]="костями",
                ["helmets"]="шлемами", ["breastplates"]="нагрудниками", ["gauntlets"]="латными перчатками", ["boots"]="сапогами",
            };
        private static readonly System.Collections.Generic.Dictionary<string,string> Interiors =
            new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
            {
                ["meteorite"] = "исполинского метеорита",
                ["mote of light"] = "исполинской искорки света",
                ["star in a bottle"] = "исполинской звезды в бутылке",
                ["telescope"] = "исполинского телескопа",
                ["miniature clock"] = "исполинских миниатюрных часов",
                ["moment in time chosen arbitrarily"] = "исполинского мгновения, выбранного наугад",
                ["hourglass"] = "исполинских песочных часов",
                ["atomic clock"] = "исполинских атомных часов",
                ["pinch of salt"] = "исполинской щепотки соли",
                ["dram of brine"] = "исполинской меры рассола в один драм",
                ["spice root"] = "исполинского пряного корня",
                ["leaf"] = "исполинского листа",
                ["block of ice"] = "исполинской ледяной глыбы",
                ["miniature glacier"] = "исполинского миниатюрного ледника",
                ["snowflake"] = "исполинской снежинки",
                ["icicle"] = "исполинской сосульки",
                ["quill"] = "исполинского писчего пера",
                ["inkwell"] = "исполинской чернильницы",
                ["scroll"] = "исполинского свитка",
                ["coin"] = "исполинской монеты",
                ["good omen"] = "исполинского доброго знамения",
                ["bad omen"] = "исполинского дурного знамения",
                ["token"] = "исполинского жетона",
                ["charm"] = "исполинского оберега",
                ["vessel of the Fates"] = "исполинского сосуда Судеб",
                ["circuitboard"] = "исполинской печатной платы",
                ["circuit"] = "исполинской схемы",
                ["logic gate"] = "исполинского логического вентиля",
                ["light bulb"] = "исполинской лампочки",
                ["battery"] = "исполинской батареи",
                ["vacuum tube"] = "исполинской электронной лампы",
                ["oscilloscope"] = "исполинского осциллографа",
                ["compass"] = "исполинского компаса",
                ["altimeter"] = "исполинского высотомера",
                ["astrolabe"] = "исполинской астролябии",
                ["map"] = "исполинской карты",
                ["sextant"] = "исполинского секстанта",
                ["bedroll"] = "исполинской спальной скатки",
                ["journal"] = "исполинского путевого дневника",
                ["boat"] = "исполинской лодки",
                ["pair of sandals"] = "исполинской пары сандалий",
                ["one-sided die"] = "исполинской одногранной игральной кости",
                ["two-sided die"] = "исполинской двугранной игральной кости",
                ["three-sided die"] = "исполинской трёхгранной игральной кости",
                ["four-sided die"] = "исполинской четырёхгранной игральной кости",
                ["five-sided die"] = "исполинской пятигранной игральной кости",
                ["six-sided die"] = "исполинской шестигранной игральной кости",
                ["seven-sided die"] = "исполинской семигранной игральной кости",
                ["eight-sided die"] = "исполинской восьмигранной игральной кости",
                ["nine-sided die"] = "исполинской девятигранной игральной кости",
                ["ten-sided die"] = "исполинской десятигранной игральной кости",
                ["twelve-sided die"] = "исполинской двенадцатигранной игральной кости",
                ["twenty-sided die"] = "исполинской двадцатигранной игральной кости",
                ["prism"]="исполинской призмы", ["glass"]="исполинского стеклянного сосуда", ["mirror"]="исполинского зеркала",
                ["jewel"]="исполинского драгоценного камня", ["ruby"]="исполинского рубина", ["sapphire"]="исполинского сапфира",
                ["emerald"]="исполинского изумруда", ["agate"]="исполинского агата", ["jasper stone"]="исполинского куска яшмы",
                ["gemstone"]="исполинского самоцвета", ["amethyst"]="исполинского аметиста", ["peridot"]="исполинского хризолита",
                ["sword"]="исполинского меча", ["mace"]="исполинской булавы", ["axe"]="исполинского топора",
                ["iron gauntlet"]="исполинской железной латной перчатки", ["skull"]="исполинского черепа", ["hammer"]="исполинского молота",
                ["pummel"]="исполинского навершия рукояти", ["helmet"]="исполинского шлема", ["breastplate"]="исполинского нагрудника",
                ["gauntlet"]="исполинской латной перчатки", ["boot"]="исполинского сапога",
            };
        private static readonly System.Collections.Generic.Dictionary<string,string> Arms =
            new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
            {
                ["sword"]="мечом", ["mace"]="булавой", ["axe"]="топором", ["iron gauntlet"]="железной латной перчаткой",
                ["skull"]="черепом", ["hammer"]="молотом", ["pummel"]="навершием рукояти", ["helmet"]="шлемом",
                ["breastplate"]="нагрудником", ["gauntlet"]="латной перчаткой", ["boot"]="сапогом",
            };
        private static bool TryWeddingWeapon(string clause, out string translated)
        {
            translated=null;
            const string opening="after murdering a foe with ";
            if (!clause.StartsWith(opening,StringComparison.OrdinalIgnoreCase)) return false;
            string description=clause.Substring(opening.Length);
            if(description.StartsWith("an ",StringComparison.OrdinalIgnoreCase)) description=description.Substring(3);
            else if(description.StartsWith("a ",StringComparison.OrdinalIgnoreCase)) description=description.Substring(2);
            var pair=description.Split(new[]{" made of "},StringSplitOptions.None);
            if(pair.Length!=2 || !Arms.TryGetValue(pair[0],out string weapon) || !Materials.TryGetValue(pair[1],out string material))
                return false;
            translated="После того как враг был сражён "+weapon+" из "+material;
            return true;
        }

        private static bool WeddingTail(string clause, string prefix, System.Collections.Generic.Dictionary<string,string> lexicon, out string value)
        {
            value=null;
            return clause.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)
                && lexicon.TryGetValue(clause.Substring(prefix.Length),out value);
        }

        internal static void Postfix(string input, ref string __result)
        {
            if (!TranslationEngine.Initialized || !TranslationEngine.IsEnabled || string.IsNullOrEmpty(input)
                || !input.StartsWith(Query,StringComparison.Ordinal)
                || input.IndexOf(" вступает в брак с Аргивом",StringComparison.Ordinal)<0
                || string.IsNullOrEmpty(__result)) return;
            int separator=__result.IndexOf(", ",StringComparison.Ordinal);
            if(separator<=0) return;
            string clause=__result.Substring(0,separator), translated;
            if(!Phrases.TryGetValue(clause,out translated))
            {
                if(WeddingTail(clause,"waist deep in a lake of ",Materials,out string material))
                    translated="По пояс в озере из "+material;
                else if(WeddingTail(clause,"in a cathedral ornamented with ",Decorations,out string jewels))
                    translated="В соборе, украшенном "+jewels;
                else if(WeddingTail(clause,"inside a colossal ",Interiors,out string inside))
                    translated="Внутри "+inside;
                else if(TryWeddingWeapon(clause,out string weaponPhrase))
                    translated=weaponPhrase;
                else if(clause.StartsWith("adorned with ",StringComparison.OrdinalIgnoreCase))
                {
                    var pair=clause.Substring("adorned with ".Length).Split(new[]{" and "},StringSplitOptions.None);
                    if(pair.Length==2 && Decorations.TryGetValue(pair[0],out string a) && Decorations.TryGetValue(pair[1],out string b))
                        translated="В убранстве с "+a+" и "+b;
                    else return;
                }
                else return;
            }
            __result=translated+__result.Substring(separator);
        }

    }
}
