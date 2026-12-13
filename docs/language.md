# Writing scripts

Scripts are written in a small language that looks like C. Start from
File > New > Starter menu to see most of it in use.

## The basics

The game starts a script at main. A script that should keep running needs a loop, and that loop must call WAIT(0) so
the game can draw its next frame. Without it the game freezes; the compiler warns about loops that forget.

    void main()
    {
        while (true)
        {
            WAIT(0);
            // runs once per frame
        }
    }

## Types

    int count = 5;               whole number; also used for cars, people, models and other things the game hands out
    float speed = 2.5;           number with decimals
    bool isOpen = true;
    char* name = "text";         fixed text
    char label[16] = "Page ";    text that can change; the size is 16, 32 or 64
    vec3 place = vec3(1, 2, 3);  position or direction, with .x .y .z
    int scores[10];              array; scores[0] to scores[9], and scores.length
    const int KEY = 65;          fixed value that takes no memory

Variables declared outside functions keep their value while the script runs. They start at zero unless given a value.
Large arrays must be declared there.

A whole number becomes a float by itself. The other way round needs (int), which drops the decimals.

## Text

    label = "Score: ";
    label += 250;                the label is now "Score: 250"
    label += " points";

To compare text, use COMPARE_STRING(a, b).

## Vectors

    vec3 above = place + vec3(0, 0, 2);
    vec3 half = place / 2;

A native that takes a position as three floats accepts one vec3 in their place.

## Statements

if / else, while, do / while, for, switch, break, continue and return work as in C. Assignments are statements, so
they cannot be used inside an expression. There is no ?: operator.

&& and || skip their right side when the left side decides the answer.

## Functions

    int Add(int a, int b)
    {
        return a + b;
    }

    void AddOne(int* value)      changes the caller's variable: AddOne(&count);
    {
        *value = *value + 1;
    }

Functions can be in any order.

## Natives

Natives are the game's own functions, always in capitals. The status bar shows what the one at the cursor expects, and
Ctrl+Space lists names that match what you have typed. Natives that give back a value through a variable need & :

    int ped;
    GET_PLAYER_CHAR(CONVERT_INT_TO_PLAYERINDEX(GET_PLAYER_ID()), &ped);

What each native expects was learned from how the game's own scripts call it. To see a native in use, type its name in
the "Search inside scripts" box.

## Built in

    HASH("infernus")             the number the game uses for a model name
    GLOBAL[500]                  a variable shared by all the game's scripts; changing the wrong one can break a save

## Keys

IS_GAME_KEYBOARD_KEY_JUST_PRESSED takes a keyboard scan code:

    F1 to F10   59 to 68         arrow up     200       number pad 8   72
    Enter       28               arrow down   208       number pad 2   80
    Backspace   14               arrow left   203       number pad 5   76
    Space       57               arrow right  205       number pad 0   82
